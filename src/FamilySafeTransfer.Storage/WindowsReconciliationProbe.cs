using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

/// <summary>Read-only mapped-path inspection; file reads hold ordinary ancestors, not a snapshot or restart identity proof.</summary>
public sealed class WindowsReconciliationProbe : IReadOnlyReconciliationProbe
{
    public async ValueTask<ReconciliationObservation> InspectAsync(ReconciliationTarget target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        cancellationToken.ThrowIfCancellationRequested();
        if (target.Endpoint.Kind != EndpointKind.Windows) throw new DomainException("Windows inspection requires a Windows mapping.");
        try
        {
            List<string> chain = [target.Path];
            for (DirectoryInfo? parent = Directory.GetParent(target.Path); parent is not null; parent = parent.Parent) chain.Add(parent.FullName);
            chain.Reverse();
            FileAttributes attributes = default;
            for (int index = 0; index < chain.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                attributes = File.GetAttributes(chain[index]);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0
                    || (index < chain.Count - 1 && !attributes.HasFlag(FileAttributes.Directory)))
                    return ReconciliationObservation.Capture(target, ReconciliationObjectKind.Unsupported);
            }
            if (attributes.HasFlag(FileAttributes.Directory)) return ReconciliationObservation.Capture(target, ReconciliationObjectKind.Directory);
            await using WindowsProtectedReadLease lease = WindowsProtectedReadLease.Open(target);
            WindowsProtectedReadObservation read = await lease.ObserveAsync(cancellationToken).ConfigureAwait(false);
            return ReconciliationObservation.Capture(target, ReconciliationObjectKind.File, read.File, read.Identity, read.Namespace);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        { return ReconciliationObservation.Capture(target, ReconciliationObjectKind.Missing); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DomainException)
        { return ReconciliationObservation.Capture(target, ReconciliationObjectKind.Unreadable); }
    }
}
