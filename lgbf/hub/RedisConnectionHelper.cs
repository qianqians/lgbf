using System.Globalization;
using StackExchange.Redis;

namespace hub;

public class RedisConnectionHelper
{
    private static readonly int RecoverRetry = 5;
    private static readonly int ConnectRetry = 3;
    private static readonly int ConnectTimeout = 5000;
    private static readonly int KeepAlive = 30;

    private readonly int _waitTimeout = 15000; //15s
    private readonly string _conUrl;
    private readonly string _conName;
    private readonly string _pwd;
    private readonly string _conf;
    private readonly int _db;
    private readonly int _recoverRetryDelayMs = 200;
    private int _recoverCnt = 0;
    private int _inRecover = 0;

    // Completion signal of the latest recovery round. A completed `true` task means
    // "no recovery in flight, connection is healthy". Waiters await the task they
    // observed, so late arrivals never block on a handle that was already reset
    // (the old ManualResetEvent Set/Sleep/Reset dance dropped them into a full
    // _waitTimeout wait even though the connection had already recovered).
    private TaskCompletionSource<bool> _recoverSignal;

    public RedisConnectionHelper(string conUrl, string conName, string pwd, int db = 0)
    {
        _conUrl = conUrl;
        _conName = conName;
        _pwd = pwd;
        _db = db;
        _conf = BuildConfig(conUrl, conName);
        _recoverSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _recoverSignal.TrySetResult(true);
    }

    public void ConnectOnStartup(ref ConnectionMultiplexer? connectionMultiplexer, ref IDatabase? database, ref ISubscriber? subscriber)
    {
        try
        {
            if (connectionMultiplexer != null)
            {
                connectionMultiplexer.Close(allowCommandsToComplete: false);
            }

            connectionMultiplexer = ConnectionMultiplexer.Connect(_conf);
            database = connectionMultiplexer.GetDatabase(_db);
            subscriber = connectionMultiplexer.GetSubscriber();
        }
        catch (StackExchange.Redis.RedisConnectionException ex)
        {
            Log.Err("Can NOT connect to Redis! connectRetry={0}, connectTimeout={1}ms, conex:{2}, _conf:{3}",
                ConnectRetry, ConnectTimeout, ex, _conf);
            throw;
        }
    }

    public void Recover(ref ConnectionMultiplexer connectionMultiplexer, ref IDatabase database, ref ISubscriber? subscriber, Exception e, Action? afterRecover = null)
    {
        if (Interlocked.CompareExchange(ref _inRecover, 1, 0) == 0)
        {
            // Winner: run the recovery and publish the outcome through a fresh signal.
            var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _recoverSignal, signal);

            Log.Err("Redis Exception: {0}", e);
            Log.Info("Reconnect for {0}, count={1}", _conName, Interlocked.Increment(ref _recoverCnt));

            var succeeded = false;
            try
            {
                connectionMultiplexer.Close(allowCommandsToComplete: false);

                var delay = _recoverRetryDelayMs;
                for (var i = 0; i < RecoverRetry; i++)
                {
                    try
                    {
                        connectionMultiplexer = ConnectionMultiplexer.Connect(_conf);
                        database = connectionMultiplexer.GetDatabase(_db);
                        subscriber = connectionMultiplexer.GetSubscriber();
                        succeeded = true;
                        break;
                    }
                    catch (StackExchange.Redis.RedisConnectionException ex)
                    {
                        Log.Warn("Recover retry failed for {0}, attempt={1}, ex={2}", _conName, i + 1, ex.Message);
                        Thread.Sleep(delay);
                        delay = Math.Min(delay * 2, 2000);
                    }
                }

                if (succeeded)
                {
                    signal.TrySetResult(true);
                    afterRecover?.Invoke();
                }
                else
                {
                    signal.TrySetResult(false);
                    throw new InvalidOperationException("Redis recover failed",
                        new StackExchange.Redis.RedisConnectionException(ConnectionFailureType.UnableToResolvePhysicalConnection, "Redis recover failed"));
                }
            }
            catch (Exception ex)
            {
                signal.TrySetResult(false);
                Log.Err("Recover failed! RecoverCount={0}, connectRetry={1}, connectTimeout={2}ms, _conf={3}, ex={4}",
                    _recoverCnt, ConnectRetry, ConnectTimeout, _conf, ex);
                if (ex is InvalidOperationException)
                {
                    throw;
                }
                throw new InvalidOperationException("Redis recover failed", ex);
            }
            finally
            {
                Volatile.Write(ref _inRecover, 0);
            }
        }
        else
        {
            // Loser: wait for the outcome of the recovery round we observed. If the
            // signal is already completed, this returns immediately.
            var signal = Volatile.Read(ref _recoverSignal);
            if (!signal.Task.Wait(_waitTimeout))
            {
                throw new TimeoutException($"recover timeout after {_waitTimeout}ms for {_conName}");
            }

            if (!signal.Task.Result)
            {
                throw new InvalidOperationException("Redis recover failed");
            }
        }
    }


    string BuildConfig(string conUrl, string conName)
    {
        Span<char> buf = stackalloc char[512];
        if (string.IsNullOrEmpty(_pwd))
        {
            return string.Create(CultureInfo.InvariantCulture, buf, $"{conUrl}," +
                $"connectRetry={ConnectRetry},connectTimeout={ConnectTimeout}," +
                $"keepAlive={KeepAlive},resolveDns={true},name={conName}");
        }
        return string.Create(CultureInfo.InvariantCulture, buf, $"{conUrl}," +
            $"password={_pwd},connectRetry={ConnectRetry},connectTimeout={ConnectTimeout}," +
            $"keepAlive={KeepAlive},resolveDns={true},name={conName}");
    }
}
