namespace Aneiang.Yarp.Storage;

/// <summary>
/// Optional repository capability for loading clusters and their destinations from the same
/// storage snapshot. Existing cluster providers are not required to implement it.
/// </summary>
public interface IClusterSnapshotReader
{
    /// <summary>Read the clusters and their destinations using the repository's existing matching rules.</summary>
    Task<IReadOnlyList<ClusterReadSnapshot>> GetClustersWithDestinationsAsync(CancellationToken ct = default);
}

/// <summary>A persisted cluster and the destinations selected for it, possibly empty.</summary>
public sealed record ClusterReadSnapshot(ClusterEntity Cluster, IReadOnlyList<DestinationEntity> Destinations);
