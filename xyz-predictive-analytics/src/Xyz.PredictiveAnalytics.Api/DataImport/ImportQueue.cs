using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace Xyz.PredictiveAnalytics.Api.DataImport;

/// <summary>In-process hand-off from the upload endpoint to <see cref="ImportWorker"/>. Swap for RabbitMQ/Kafka when workers move out of process.</summary>
public sealed class ImportQueue
{
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>();

    public ValueTask EnqueueAsync(Guid jobId, CancellationToken cancellationToken) =>
        _channel.Writer.WriteAsync(jobId, cancellationToken);

    public IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAllAsync(cancellationToken);
}

public sealed class ImportFileStore(IOptions<ImportOptions> options)
{
    private readonly string _root = options.Value.ResolveStoragePath();

    public string PathFor(Guid jobId, string fileType) => Path.Combine(_root, $"{jobId:N}.{fileType}");

    public async Task SaveAsync(Guid jobId, string fileType, IFormFile file, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_root);
        await using var target = File.Create(PathFor(jobId, fileType));
        await file.CopyToAsync(target, cancellationToken);
    }

    public StreamReader OpenText(Guid jobId, string fileType) =>
        new(PathFor(jobId, fileType), detectEncodingFromByteOrderMarks: true);

    public void Delete(Guid jobId, string fileType)
    {
        var path = PathFor(jobId, fileType);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
