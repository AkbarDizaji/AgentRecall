using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using AgentRecall.Core.Abstractions;
using AgentRecall.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace AgentRecall.Infrastructure.Embeddings;

/// <summary>
/// The local socket through which hook processes borrow the embedding model an MCP server has
/// already loaded. Claude Code starts a fresh process for every hook, so without this each prompt
/// would load the model again; the MCP server lives for the whole session and loads it once.
///
/// The protocol is length-prefixed binary. On connect the server sends the model id and vector
/// size; each request is a text and each reply its vector, with a zero length meaning the text
/// could not be embedded.
/// </summary>
public static class SharedEmbeddingSocket
{
    /// <summary>Longest socket path every supported OS accepts (macOS allows 104 bytes).</summary>
    private const int MaxPathBytes = 100;

    /// <summary>
    /// The socket for <paramref name="options"/>'s data directory. It lives in the data directory
    /// when the path is short enough, and otherwise in the temp folder under a name derived from it,
    /// so two data directories never share a model server.
    /// </summary>
    public static string PathFor(AgentRecallOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var inData = Path.Combine(options.DataDirectory, "embedding.sock");
        if (Encoding.UTF8.GetByteCount(inData) < MaxPathBytes)
        {
            return inData;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(options.DataDirectory)))[..16].ToLowerInvariant();
        var temp = OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp";
        return Path.Combine(temp, $"agentrecall-{hash}.sock");
    }

    internal static async Task WriteTextAsync(Stream stream, string text, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await WriteInt32Async(stream, bytes.Length, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<string> ReadTextAsync(Stream stream, CancellationToken cancellationToken)
    {
        var length = await ReadInt32Async(stream, cancellationToken).ConfigureAwait(false);
        if (length is < 0 or > 1_000_000)
        {
            throw new IOException("Malformed embedding request.");
        }

        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }

    internal static async Task WriteVectorAsync(Stream stream, float[] vector, CancellationToken cancellationToken)
    {
        await WriteInt32Async(stream, vector.Length, cancellationToken).ConfigureAwait(false);
        var bytes = new byte[vector.Length * sizeof(float)];
        for (var i = 0; i < vector.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float)), vector[i]);
        }

        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<float[]> ReadVectorAsync(Stream stream, CancellationToken cancellationToken)
    {
        var length = await ReadInt32Async(stream, cancellationToken).ConfigureAwait(false);
        if (length is < 0 or > 65_536)
        {
            throw new IOException("Malformed embedding reply.");
        }

        var bytes = new byte[length * sizeof(float)];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        var vector = new float[length];
        for (var i = 0; i < length; i++)
        {
            vector[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * sizeof(float)));
        }

        return vector;
    }

    internal static async Task WriteInt32Async(Stream stream, int value, CancellationToken cancellationToken)
    {
        var bytes = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<int> ReadInt32Async(Stream stream, CancellationToken cancellationToken)
    {
        var bytes = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        return BinaryPrimitives.ReadInt32LittleEndian(bytes);
    }

    /// <summary>Connects to <paramref name="path"/>, or returns null when nothing answers there.</summary>
    internal static async Task<Socket?> TryConnectAsync(string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), cts.Token).ConfigureAwait(false);
            return socket;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException)
        {
            socket.Dispose();
            return null;
        }
    }
}

/// <summary>
/// Serves an already-loaded embedding model on <see cref="SharedEmbeddingSocket"/>. Every MCP
/// server runs one, but only the first to bind the socket serves; the others check back every few
/// seconds and take over when that one goes away, so a crash in one session is covered by another.
/// </summary>
public sealed class SharedEmbeddingServer
{
    private static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(5);

    private readonly IEmbeddingProvider _model;
    private readonly string _path;
    private readonly ILogger _logger;

    public SharedEmbeddingServer(IEmbeddingProvider model, AgentRecallOptions options, ILogger logger)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        ArgumentNullException.ThrowIfNull(options);
        _path = SharedEmbeddingSocket.PathFor(options);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>True while this process is the one serving the socket.</summary>
    public bool IsServing { get; private set; }

    /// <summary>
    /// Loads the model, then serves it whenever no other process does, until cancelled. Returns at
    /// once when there is no model to serve.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // Loading takes a moment; it happens here, off the MCP request loop.
        if (!await Task.Run(() => _model.IsAvailable, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            using var listener = await TryBindAsync(cancellationToken).ConfigureAwait(false);
            if (listener is not null)
            {
                await ServeAsync(listener, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                await Task.Delay(RetryEvery, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<Socket?> TryBindAsync(CancellationToken cancellationToken)
    {
        // Another process answering means it serves; a socket file nobody answers on is left over
        // from one that died, and is cleared so this one can take its place.
        using (var existing = await SharedEmbeddingSocket.TryConnectAsync(_path, TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false))
        {
            if (existing is not null)
            {
                return null;
            }
        }

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.Delete(_path);
            listener.Bind(new UnixDomainSocketEndPoint(_path));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            listener.Listen(16);
            return listener;
        }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException)
        {
            // Another server bound it first.
            listener.Dispose();
            return null;
        }
    }

    private async Task ServeAsync(Socket listener, CancellationToken cancellationToken)
    {
        IsServing = true;
        _logger.LogInformation("Serving the embedding model to hooks on {Path}.", _path);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
                _ = Task.Run(() => HandleAsync(client, cancellationToken), cancellationToken);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
        finally
        {
            IsServing = false;
            try
            {
                File.Delete(_path);
            }
            catch (IOException)
            {
            }
        }
    }

    private async Task HandleAsync(Socket client, CancellationToken cancellationToken)
    {
        using (client)
        await using (var stream = new NetworkStream(client, ownsSocket: false))
        {
            try
            {
                await SharedEmbeddingSocket.WriteTextAsync(stream, _model.ModelId, cancellationToken).ConfigureAwait(false);
                await SharedEmbeddingSocket.WriteInt32Async(stream, _model.Dimensions, cancellationToken).ConfigureAwait(false);

                while (!cancellationToken.IsCancellationRequested)
                {
                    var text = await SharedEmbeddingSocket.ReadTextAsync(stream, cancellationToken).ConfigureAwait(false);
                    float[] vector;
                    try
                    {
                        vector = await _model.EmbedAsync(text, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Could not embed a text for a hook.");
                        vector = [];
                    }

                    await SharedEmbeddingSocket.WriteVectorAsync(stream, vector, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is EndOfStreamException or IOException or SocketException or OperationCanceledException)
            {
                // The hook finished and closed its end.
            }
        }
    }
}

/// <summary>
/// The embedding provider every process uses. It borrows the model from a running MCP server
/// through <see cref="SharedEmbeddingSocket"/> when one answers, and loads the model itself only
/// when none does, so a hook normally pays a few milliseconds instead of loading the model.
/// </summary>
public sealed class SharedEmbeddingProvider : IEmbeddingProvider, IDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(300);

    private readonly IEmbeddingProvider _local;
    private readonly AgentRecallOptions _options;
    private readonly Lock _gate = new();
    private Remote? _remote;
    private bool _probed;

    public SharedEmbeddingProvider(IEmbeddingProvider local, AgentRecallOptions options)
    {
        _local = local ?? throw new ArgumentNullException(nameof(local));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>
    /// True when this process reached a shared model server. Probes the socket the first time it
    /// is read; false when embeddings are turned off.
    /// </summary>
    public bool ReachedServer
    {
        get
        {
            Probe();
            return _remote is not null;
        }
    }

    /// <summary>True when the model can be loaded in this process, without a server.</summary>
    public bool LocalAvailable => _local.IsAvailable;

    public bool IsAvailable => ReachedServer || _local.IsAvailable;

    public int Dimensions => ReachedServer ? _remote!.Dimensions : _local.Dimensions;

    public string ModelId => ReachedServer ? _remote!.ModelId : _local.ModelId;

    public async ValueTask<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default)
    {
        if (ReachedServer)
        {
            var remote = _remote!;
            try
            {
                var stream = remote.Stream;
                await SharedEmbeddingSocket.WriteTextAsync(stream, text ?? string.Empty, cancellationToken).ConfigureAwait(false);
                var vector = await SharedEmbeddingSocket.ReadVectorAsync(stream, cancellationToken).ConfigureAwait(false);
                if (vector.Length > 0)
                {
                    return vector;
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException or ObjectDisposedException)
            {
                // The server went away mid-run; finish on the local model.
                lock (_gate)
                {
                    _remote = null;
                }

                remote.Dispose();
            }
        }

        return await _local.EmbedAsync(text ?? string.Empty, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _remote?.Dispose();
    }

    private void Probe()
    {
        lock (_gate)
        {
            if (_probed)
            {
                return;
            }

            _probed = true;
            if (!_options.EmbeddingsEnabled)
            {
                return;
            }

            var path = SharedEmbeddingSocket.PathFor(_options);
            var socket = SharedEmbeddingSocket.TryConnectAsync(path, ConnectTimeout, CancellationToken.None)
                .GetAwaiter().GetResult();
            if (socket is null)
            {
                return;
            }

            var stream = new NetworkStream(socket, ownsSocket: true);
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var modelId = SharedEmbeddingSocket.ReadTextAsync(stream, cts.Token).GetAwaiter().GetResult();
                var dimensions = SharedEmbeddingSocket.ReadInt32Async(stream, cts.Token).GetAwaiter().GetResult();

                // A server running a different model would hand back vectors the stored ones
                // cannot be compared with.
                if (!string.Equals(modelId, _local.ModelId, StringComparison.Ordinal) || dimensions <= 0)
                {
                    stream.Dispose();
                    return;
                }

                _remote = new Remote(stream, modelId, dimensions);
            }
            catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException or OperationCanceledException)
            {
                stream.Dispose();
            }
        }
    }

    private sealed record Remote(NetworkStream Stream, string ModelId, int Dimensions) : IDisposable
    {
        public void Dispose() => Stream.Dispose();
    }
}
