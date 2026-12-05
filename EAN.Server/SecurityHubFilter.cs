using Microsoft.AspNetCore.SignalR;
using System.Threading.RateLimiting;

// Shared by all connections and sessions for the same authenticated main profile.
public sealed class MemberInvocationLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<long> _limiter = PartitionedRateLimiter.Create<long, long>(id =>
        RateLimitPartition.GetFixedWindowLimiter(id, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
        }));
    public RateLimitLease Acquire(long id) => _limiter.AttemptAcquire(id);
    public void Dispose() => _limiter.Dispose();
}

public sealed class SecurityHubFilter(EveAuthentication auth, MemberInvocationLimiter limiter) : IHubFilter
{
    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocation,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        var session = invocation.Context.GetHttpContext()?.Items["ActeveSession"] as EveSession;
        if (session is null || !auth.IsSessionCurrent(session))
        {
            invocation.Context.Abort();
            throw new HubException("Sign in again.");
        }
        using var lease = limiter.Acquire(session.Member.CharacterId);
        if (!lease.IsAcquired) throw new HubException("Too many requests. Please try again shortly.");
        return await next(invocation);
    }
}
