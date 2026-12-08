namespace Gizlet.Core.Publish;

/// <summary>
/// Signing in to gizlet.io with the device flow (RFC 8628), as Gizlet OS does: ask for a code,
/// let the account confirm it in the browser, and poll every <c>interval</c> seconds until the
/// token comes, adding 5 seconds on <c>slow_down</c>. The Launcher never sees the password.
/// </summary>
public static class DeviceSignIn
{
    /// <summary>The poll interval when the answer gives none.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Runs the flow to its end. <paramref name="started"/> gets the code to show and the page to
    /// open as soon as it is known. Throws <see cref="PublishException"/> with
    /// <see cref="PublishErrors.AccessDenied"/> or <see cref="PublishErrors.ExpiredToken"/> when the
    /// account refused or the code ran out.
    /// </summary>
    public static async Task<string> RunAsync(PublishClient client, Action<DeviceAuthorization> started,
        Func<TimeSpan, CancellationToken, Task>? delay = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(started);
        delay ??= Task.Delay;
        var authorization = await client.DeviceCodeAsync(cancellationToken).ConfigureAwait(false);
        if (authorization.DeviceCode.Length == 0 || authorization.UserCode.Length == 0)
        {
            throw new PublishException(200, PublishErrors.Server, "no device code");
        }
        started(authorization);
        var interval = authorization.Interval > 0 ? TimeSpan.FromSeconds(authorization.Interval) : DefaultInterval;
        var lifetime = authorization.ExpiresIn > 0 ? TimeSpan.FromSeconds(authorization.ExpiresIn) : TimeSpan.FromMinutes(15);
        var waited = TimeSpan.Zero;
        while (true)
        {
            await delay(interval, cancellationToken).ConfigureAwait(false);
            waited += interval;
            string? token, error;
            try
            {
                (token, error) = await client.DeviceTokenAsync(authorization.DeviceCode, cancellationToken).ConfigureAwait(false);
            }
            catch (PublishException e) when (e.Transient && waited < lifetime)
            {
                // Offline for a moment: the code is still good, so keep asking.
                continue;
            }
            if (token is not null) return token;
            switch (error)
            {
                case PublishErrors.AuthorizationPending:
                    break;
                case PublishErrors.SlowDown:
                    interval += TimeSpan.FromSeconds(5);
                    break;
                default:
                    throw new PublishException(400, error ?? PublishErrors.Server, error);
            }
            if (waited >= lifetime) throw new PublishException(400, PublishErrors.ExpiredToken, "the code expired");
        }
    }
}
