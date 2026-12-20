using Aneiang.Yarp.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.Services;

/// <summary>
/// Auto-registration hosted service: registers on start (with exponential backoff retry),
/// sends periodic heartbeat, unregisters on stop.
/// </summary>
internal sealed class GatewayRegistrationHostedService : IHostedService
{
    private readonly GatewayAutoRegistrationClient _client;
    private readonly ILogger<GatewayRegistrationHostedService> _logger;
    private readonly GatewayRegistrationOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly object _lifecycle = new();
    private readonly CancellationTokenSource _stopScheduling = new();
    private readonly CancellationTokenSource _abortInFlight = new();
    private volatile bool _stopping;
    private Task? _startTask;
    private Task? _heartbeatTask;
    private Task? _stopTask;

    private const int MaxRetries = 5;
    private const int MinHeartbeatIntervalSeconds = 5;
    private const int MaxHeartbeatIntervalSeconds = 3600;
    private const int DefaultHeartbeatIntervalSeconds = 30;

    private static readonly TimeSpan[] RetryDelays =
    {
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(16),
        TimeSpan.FromSeconds(30)
    };

    public GatewayRegistrationHostedService(
        GatewayAutoRegistrationClient client,
        ILogger<GatewayRegistrationHostedService> logger,
        IOptions<GatewayRegistrationOptions> options,
        TimeProvider? timeProvider = null)
    {
        _client = client;
        _logger = logger;
        _options = options.Value;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task StartAsync(CancellationToken ct)
    {
        lock (_lifecycle)
        {
            if (_stopping)
                return Task.CompletedTask;

            // Publish one task without running registration under the lifecycle lock.
            return _startTask ??= Task.Run(() => StartCoreAsync(ct));
        }
    }

    private async Task StartCoreAsync(CancellationToken ct)
    {
        if (!RegistrationOptionsResolver.IsEnabled(_options))
        {
            _logger.LogDebug("Auto-registration disabled (no GatewayUrl configured), skipping");
            return;
        }

        _logger.LogDebug("Auto-registration starting...");

        using var retryCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopScheduling.Token);
        using var callCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, _abortInFlight.Token);
        for (int attempt = 0; attempt < MaxRetries; attempt++)
        {
            try
            {
                if (_stopping || ct.IsCancellationRequested)
                    return;

                if (await _client.RegisterAsync(callCancellation.Token).ConfigureAwait(false))
                {
                    _logger.LogDebug("Auto-registration complete");
                    lock (_lifecycle)
                    {
                        if (!_stopping && !ct.IsCancellationRequested)
                            StartHeartbeatIfEnabled();
                    }
                    return;
                }

                // Non-exception failure (e.g. gateway returned error), still retry
                if (attempt < MaxRetries - 1)
                {
                    var delay = RetryDelays[Math.Min(attempt, RetryDelays.Length - 1)];
                    _logger.LogInformation(
                        "Registration attempt {Attempt}/{MaxRetries} failed, retrying in {Delay}s...",
                        attempt + 1, MaxRetries, delay.TotalSeconds);
                    await Task.Delay(delay, retryCancellation.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (retryCancellation.IsCancellationRequested)
            {
                _logger.LogInformation("Auto-registration cancelled during shutdown");
                return;
            }
            catch (Exception ex)
            {
                if (attempt < MaxRetries - 1)
                {
                    var delay = RetryDelays[Math.Min(attempt, RetryDelays.Length - 1)];
                    _logger.LogWarning(ex,
                        "Registration attempt {Attempt}/{MaxRetries} failed, retrying in {Delay}s...",
                        attempt + 1, MaxRetries, delay.TotalSeconds);
                    try
                    {
                        await Task.Delay(delay, retryCancellation.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
                else
                {
                    _logger.LogWarning(ex,
                        "Auto-registration failed after {MaxRetries} attempts, service continues without gateway registration",
                        MaxRetries);
                }
            }
        }
    }

    public Task StopAsync(CancellationToken ct)
    {
        lock (_lifecycle)
        {
            if (_stopTask is not null)
                return _stopTask;

            _stopping = true;
            var start = _startTask ?? Task.CompletedTask;
            var heartbeat = _heartbeatTask ?? Task.CompletedTask;
            return _stopTask = Task.Run(() => StopCoreAsync(start, heartbeat, ct));
        }
    }

    private async Task StopCoreAsync(Task start, Task heartbeat, CancellationToken ct)
    {
        // Stop ticks and retries, but let an already-sent request finish before DELETE.
        var drained = Task.WhenAll(_stopScheduling.CancelAsync(), start, heartbeat);
        try
        {
            await drained.WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogWarning("Gateway registration drain exceeded shutdown deadline; skipping unregistration");
            _ = CleanUpLateDrainAsync(drained, _abortInFlight.CancelAsync());
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gateway registration drain failed; skipping unregistration");
            DisposeCancellationSources();
            return;
        }

        _logger.LogInformation("Auto-unregistration starting...");
        try
        {
            if (await _client.UnregisterAsync(ct).ConfigureAwait(false))
                _logger.LogInformation("Auto-unregistration complete");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Auto-unregistration error, service shuts down normally");
        }
        finally
        {
            DisposeCancellationSources();
        }
    }

    private async Task CleanUpLateDrainAsync(Task drained, Task aborted)
    {
        try
        {
            await Task.WhenAll(drained, aborted).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Gateway registration work ended after the shutdown deadline");
        }
        finally
        {
            DisposeCancellationSources();
        }
    }

    private void DisposeCancellationSources()
    {
        _stopScheduling.Dispose();
        _abortInFlight.Dispose();
    }

    /// <summary>
    /// Start periodic heartbeat to keep the registration alive.
    /// Respects <see cref="GatewayRegistrationOptions.HeartbeatEnabled"/> and <see cref="GatewayRegistrationOptions.HeartbeatIntervalSeconds"/>.
    /// Gateway can detect stale registrations if heartbeat stops.
    /// </summary>
    private void StartHeartbeatIfEnabled()
    {
        var heartbeatEnabled = _options.HeartbeatEnabled ?? true;

        if (!heartbeatEnabled)
        {
            _logger.LogInformation("Heartbeat disabled by configuration");
            return;
        }

        var intervalSeconds = _options.HeartbeatIntervalSeconds ?? DefaultHeartbeatIntervalSeconds;

        // Clamp to valid range
        if (intervalSeconds < MinHeartbeatIntervalSeconds)
        {
            _logger.LogWarning(
                "Heartbeat interval {Configured}s is below minimum {Min}s, using {Min}s",
                intervalSeconds, MinHeartbeatIntervalSeconds, MinHeartbeatIntervalSeconds);
            intervalSeconds = MinHeartbeatIntervalSeconds;
        }
        else if (intervalSeconds > MaxHeartbeatIntervalSeconds)
        {
            _logger.LogWarning(
                "Heartbeat interval {Configured}s exceeds maximum {Max}s, using {Max}s",
                intervalSeconds, MaxHeartbeatIntervalSeconds, MaxHeartbeatIntervalSeconds);
            intervalSeconds = MaxHeartbeatIntervalSeconds;
        }

        var interval = TimeSpan.FromSeconds(intervalSeconds);

        _heartbeatTask = RunHeartbeatLoopAsync(interval, _stopScheduling.Token, _abortInFlight.Token);
        _logger.LogInformation("Heartbeat started (interval: {Interval}s)", interval.TotalSeconds);
    }

    private async Task RunHeartbeatLoopAsync(TimeSpan interval, CancellationToken stop, CancellationToken abort)
    {
        using var timer = new PeriodicTimer(interval, _timeProvider);
        using var stopTimer = stop.UnsafeRegister(static state => ((PeriodicTimer)state!).Dispose(), timer);
        try
        {
            // Await each send; missed ticks coalesce rather than accumulating work.
            while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
            {
                if (_stopping)
                    return;

                try
                {
                    await _client.HeartbeatAsync(abort).ConfigureAwait(false);
                }
                catch (Exception ex) when (!abort.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Heartbeat failed");
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested || abort.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }
}
