namespace FamilySafeTransfer.Application;

/// <summary>A read-only payload whose normal EOF is not itself a transfer-completion receipt.</summary>
public interface IFastDownloadPayload : IAsyncDisposable
{
    public Stream Content { get; }
    public ValueTask RequireCompleteAsync(CancellationToken token);
}
