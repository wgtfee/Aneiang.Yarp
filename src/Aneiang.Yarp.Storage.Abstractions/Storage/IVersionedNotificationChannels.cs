namespace Aneiang.Yarp.Storage;

/// <summary>
/// Optional capability for credential-aware notification channel settings. The mutation
/// runs against the current stored list in one database write transaction. A false Write
/// result must leave the stored state unchanged. Callbacks must not perform I/O.
/// </summary>
public interface IVersionedNotificationChannels
{
    Task<List<NotificationChannel>> ReadChannelsStrictAsync(CancellationToken ct = default);

    Task<T> MutateChannelsAsync<T>(
        Func<List<NotificationChannel>, (bool Write, T Result)> mutate, CancellationToken ct = default);

    // Legacy single-channel update: empty secret still means preserve, evaluated on current state.
    Task<bool> UpdateLegacyChannelAsync(string id, NotificationChannelType? type, string name,
        string url, string? secret, bool enabled, CancellationToken ct = default);
}
