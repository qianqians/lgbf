namespace hub;

public class EntityMgr
{
    private const int RetryDelayMs = 8;
    private const uint LockTimeoutMs = 10_000;
    private const int LockRenewIntervalMs = 3_000;

    // Overall budget for acquiring the lock set; without it a contended lock could
    // spin the caller forever.
    private const int AcquireTimeoutMs = 10_000;

    private sealed record LockToken(string Key, string Token);

    private static async Task UnlockFunc(RedisHandle redis, List<LockToken> lockTokens)
    {
        foreach (var lockToken in lockTokens)
        {
            await redis.UnLock(lockToken.Key, lockToken.Token);
        }
        lockTokens.Clear();
    }

    private static async Task RenewLocks(RedisHandle redis, List<LockToken> lockTokens, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(LockRenewIntervalMs, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            foreach (var lockToken in lockTokens)
            {
                var renewed = await redis.LockExtend(lockToken.Key, lockToken.Token, LockTimeoutMs);
                if (!renewed)
                {
                    throw new InvalidOperationException($"lock renew failed: {lockToken.Key}");
                }
            }
        }
    }
    
    public async Task CallLockAndGetEntity(Context ctx, string[] entityIdes, Func<Entity, Entity[], Task> callback)
    {
        var redis = ctx.Redis ?? throw new InvalidOperationException("context redis is nil");
        var lockEntities = new SortedSet<string>(){ctx.Guid};
        foreach (var entity in entityIdes)
        {
            lockEntities.Add(entity);
        }

        var self = new Entity(ctx);
        var retryDelay = RetryDelayMs;
        var acquireDeadline = Environment.TickCount64 + AcquireTimeoutMs;

        List<LockToken> lockTokens;
        while (true)
        {
            lockTokens = new List<LockToken>(lockEntities.Count);
            try
            {
                // SortedSet gives a stable global acquisition order, avoiding deadlock
                // between concurrent multi-entity calls.
                foreach (var entityId in lockEntities)
                {
                    var token = Guid.NewGuid().ToString();
                    var lockKey = string.Format(RedisHelp.EntityLockKey, entityId);
                    var lockSuccess = await redis.TryLock(lockKey, token, LockTimeoutMs);
                    if (lockSuccess)
                    {
                        lockTokens.Add(new LockToken(lockKey, token));
                    }
                    else
                    {
                        break;
                    }
                }
            }
            catch
            {
                // Release any partially acquired locks before propagating.
                await UnlockFunc(redis, lockTokens);
                throw;
            }

            if (lockTokens.Count == lockEntities.Count)
            {
                break;
            }

            await UnlockFunc(redis, lockTokens);

            if (Environment.TickCount64 >= acquireDeadline)
            {
                throw new TimeoutException($"failed to acquire entity locks within {AcquireTimeoutMs}ms");
            }

            await Task.Delay(retryDelay);
            retryDelay = Math.Min(retryDelay * 2, 256);
        }

        try
        {
            var entityMap = new Dictionary<string, Entity>(entityIdes.Length);
            foreach (var entityId in entityIdes)
            {
                if (!entityMap.ContainsKey(entityId))
                {
                    entityMap.Add(entityId, new Entity(ctx.From(entityId)));
                }
            }

            using var renewCts = new CancellationTokenSource();
            var renewTask = RenewLocks(redis, lockTokens, renewCts.Token);
            try
            {
                var entities = new List<Entity>(entityMap.Count);
                foreach (var entityId in entityIdes)
                {
                    if (entityMap.TryGetValue(entityId, out var entity))
                    {
                        entities.Add(entity);
                        entityMap.Remove(entityId);
                    }
                }

                await callback(self, entities.ToArray());
            }
            finally
            {
                await renewCts.CancelAsync();
                try
                {
                    await renewTask;
                }
                catch (OperationCanceledException)
                {
                    // Expected: we canceled the renew loop ourselves. Swallow it so a
                    // pending callback exception is not masked.
                }
                catch (Exception ex)
                {
                    // A renew failure must not mask the callback's original exception.
                    Log.Err("lock renew loop ended with error: {0}", ex);
                }
            }
        }
        finally
        {
            await UnlockFunc(redis, lockTokens);
        }
    }
}
