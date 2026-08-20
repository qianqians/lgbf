using Google.Protobuf;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Newtonsoft.Json;
using StackExchange.Redis;
using System;
using System.Collections.Concurrent;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace hub;

public class RedisHandle
{
    private const int RecoverRetryDelayMs = 8;

    // Upper bound for the per-operation recover/retry loops. Without it a permanently
    // unreachable redis blocks the caller forever (and used to pin threads via Sleep).
    private const int MaxRecoverRetries = 64;

    // Upper bound for the Lock() wait-for-lock backoff; doubling past this is pointless
    // and would eventually overflow the int delay.
    private const int MaxLockWaitMs = 1024;

    private ConnectionMultiplexer? _connectionMultiplexer;
    private IDatabase? _database;
    private ISubscriber? _subscriber;
    private readonly RedisConnectionHelper _connHelper;

    // Channels subscribed through this handle; needed to restore subscriptions after
    // Recover() replaces the whole ConnectionMultiplexer.
    private readonly ConcurrentDictionary<string, Action<string?, byte[]?>> _subscriptions = new();

    public RedisHandle(string connUrl, string pwd)
    {
        _connHelper = new RedisConnectionHelper(connUrl, "RedisForCache", pwd);
        _connHelper.ConnectOnStartup(ref _connectionMultiplexer, ref _database, ref _subscriber);
    }

    private void Recover(System.Exception e)
    {
        if (_connectionMultiplexer == null || _database == null)
        {
            return;
        }
        _connHelper.Recover(ref _connectionMultiplexer, ref _database, ref _subscriber, e, ResubscribeAll);
    }

    private void ResubscribeAll()
    {
        var subscriber = _subscriber;
        if (subscriber == null)
        {
            return;
        }

        foreach (var kv in _subscriptions)
        {
            try
            {
                SubscribeOnSubscriber(subscriber, kv.Key, kv.Value);
            }
            catch (Exception ex)
            {
                Log.Err("redis resubscribe failed for channel {0}: {1}", kv.Key, ex);
            }
        }
    }

    private static bool IsTransient(Exception e)
    {
        // Server errors (wrong password, ERR replies, ...) must not trigger reconnects.
        return e is RedisTimeoutException or RedisConnectionException;
    }

    public async Task<bool> Expire(string key, int timeout)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return false;
                }
                return await _database.KeyExpireAsync(key, System.TimeSpan.FromMilliseconds(timeout));
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis Expire failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    private async Task<bool> SetStrData(string key, string data, int timeout)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return false;
                }

                if (timeout != 0)
                {
                    return await _database.StringSetAsync(key, data, System.TimeSpan.FromMilliseconds(timeout));
                }

                return await _database.StringSetAsync(key, data);
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis SetStrData failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public async Task<bool> SetData(string key, byte[] data, int timeout = 0)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return false;
                }

                RedisValue value = data;
                if (timeout != 0)
                {
                    return await _database.StringSetAsync(key, value, TimeSpan.FromMilliseconds(timeout));
                }

                return await _database.StringSetAsync(key, value);
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis SetData failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public async Task<bool> SetDataIfNotExists(string key, int data, int timeout = 0)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return false;
                }

                var expiry = timeout > 0 ? TimeSpan.FromMilliseconds(timeout) : (TimeSpan?)null;
                return await _database.StringSetAsync(key, data, expiry, when: When.NotExists);
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis SetDataIfNotExists failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public Task<bool> SetData<T>(string key, T data, int timeout = 0)
    {
        return SetStrData(key, JsonConvert.SerializeObject(data), timeout);
    }

    private async Task<RedisValue> GetStrData(string key)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return default(RedisValue);
                }

                return await _database.StringGetAsync(key);
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis GetStrData failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public async Task<byte[]?> GetData(string key)
    {
        byte[]? bin = await GetStrData(key);
        return bin;
    }

    public async ValueTask<T?> GetData<T>(string key)
    {
        byte[]? data = await GetData(key);
        if (data == null || data.Length <= 0)
        {
            return default(T);
        }

        return JsonConvert.DeserializeObject<T>(Encoding.UTF8.GetString(data));
    }

    public async Task<bool> DelData(string key)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return false;
                }

                return await _database.KeyDeleteAsync(key);
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis DelData failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public async Task<long> Publish<T>(string channel, T data) where T : IMessage<T>, new()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_subscriber == null)
                {
                    return 0;
                }

                var ntf = new Request()
                {
                    Token = channel,
                    ProtoName = typeof(T).FullName,
                    Content = data.ToByteString()
                };

                return await _subscriber.PublishAsync(RedisChannel.Literal(channel), ntf.ToByteArray());
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis Publish failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public void Subscribe(string channel, Action<string?, byte[]?> handler)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_subscriber == null)
                {
                    return;
                }

                SubscribeOnSubscriber(_subscriber, channel, handler);
                // Remember the subscription so Recover() can restore it on the fresh
                // ConnectionMultiplexer. Re-subscribing the same channel replaces the
                // previous handler.
                _subscriptions[channel] = handler;
                return;
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis Subscribe failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                Thread.Sleep(RecoverRetryDelayMs);
            }
        }
    }

    private static void SubscribeOnSubscriber(ISubscriber subscriber, string channel, Action<string?, byte[]?> handler)
    {
        var t = subscriber.Subscribe(RedisChannel.Literal(channel));
        t?.OnMessage((msg) =>
        {
            try
            {
                handler?.Invoke(msg.Channel, msg.Message);
            }
            catch (Exception e)
            {
                // A handler failure must not tear down the redis connection.
                Log.Err("redis subscribe handler failed for channel {0}: {1}", channel, e);
            }
        });
    }

    public async Task<long> PushList<T>(string key, T data)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return 0;
                }

                return await _database.ListLeftPushAsync(key, JsonConvert.SerializeObject(data));
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis PushList failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public async Task<T?> PopList<T>(string key)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return default(T);
                }

                // Pop from the right end: PushList uses ListLeftPush, so LPUSH + RPOP
                // gives FIFO order and old dirty entries are not starved by new ones.
                var data = await _database.ListRightPopAsync(key);
                if (data.IsNull)
                {
                    return default(T);
                }

                return JsonConvert.DeserializeObject<T>(data.ToString());
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis PopList failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public async ValueTask Lock(string key, string token, uint timeout)
    {
        var waitTime = 8;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    // Silently returning here used to fake a successfully taken lock.
                    throw new InvalidOperationException("redis Lock failed: database is not initialized");
                }

                var ret = await _database.LockTakeAsync(key, token, System.TimeSpan.FromMilliseconds(timeout));
                if (!ret)
                {
                    await Task.Delay(waitTime);
                    waitTime = Math.Min(waitTime * 2, MaxLockWaitMs);
                    continue;
                }
                break;
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis Lock failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public async ValueTask<bool> TryLock(string key, string token, uint timeout)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return false;
                }

                return await _database.LockTakeAsync(key, token, System.TimeSpan.FromMilliseconds(timeout));
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis TryLock failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public async ValueTask<bool> LockExtend(string key, string token, uint timeout)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return false;
                }

                return await _database.LockExtendAsync(key, token, TimeSpan.FromMilliseconds(timeout));
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis LockExtend failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public async ValueTask UnLock(string key, string token)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return;
                }

                await _database.LockReleaseAsync(key, token);
                break;
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis UnLock failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public async Task<bool> SortedSetAdd(string key, string member, double score)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return false;
                }

                return await _database.SortedSetAddAsync(key, member, score);
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis SortedSetAdd failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public async Task<double> SortedSetIncrement(string key, string member, double value)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return 0d;
                }

                return await _database.SortedSetIncrementAsync(key, member, value);
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis SortedSetIncrement failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public async Task<long?> SortedSetRank(string key, string member, Order order = Order.Descending)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return null;
                }

                return await _database.SortedSetRankAsync(key, member, order);
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis SortedSetRank failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public async Task<double?> SortedSetScore(string key, string member)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return null;
                }

                return await _database.SortedSetScoreAsync(key, member);
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis SortedSetScore failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public async Task<SortedSetEntry[]> SortedSetRangeByRankWithScores(string key, long start, long stop, Order order = Order.Descending)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return Array.Empty<SortedSetEntry>();
                }

                return await _database.SortedSetRangeByRankWithScoresAsync(key, start, stop, order);
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis SortedSetRangeByRankWithScores failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public async Task<bool> HashSet(string key, string field, string value)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return false;
                }

                return await _database.HashSetAsync(key, field, value);
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis HashSet failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }

    public async Task<string?> HashGet(string key, string field)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (_database == null)
                {
                    return null;
                }

                var value = await _database.HashGetAsync(key, field);
                return value.IsNull ? null : value.ToString();
            }
            catch (RedisException e) when (IsTransient(e))
            {
                if (attempt >= MaxRecoverRetries)
                {
                    throw new TimeoutException($"redis HashGet failed after {MaxRecoverRetries} retries", e);
                }
                Recover(e);
                await Task.Delay(RecoverRetryDelayMs);
            }
        }
    }
}
