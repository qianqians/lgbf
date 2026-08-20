using MongoDB.Bson;
namespace hub;

public class Config
{
    public required string Host = string.Empty;
    public required int Port = 0;
    public required string RedisUrl = string.Empty;
    public required string RedisPwd = string.Empty;
    public required string MongoUrl = string.Empty;

    /// <summary>Max dirty entities popped from the save queue per save cycle (0 = default).</summary>
    public int SaveBatchSize = 0;
}

public class Main
{
    private const int SaveIntervalMs = 5 * 60 * 1000;
    private const int DefaultSaveBatchSize = 256;

    private static int _saveBatchSize = DefaultSaveBatchSize;

    public static RedisHandle? Redis
    {
        get; private set;
    }

    public static MongodbProxy? Mongo
    {
        get; private set;
    }

    private static HttpService? _service;
    private static int _saveRunning;
    
    public static void Start(Config cfg)
    {
        _saveBatchSize = cfg.SaveBatchSize > 0 ? cfg.SaveBatchSize : DefaultSaveBatchSize;

        Redis = new RedisHandle(cfg.RedisUrl, cfg.RedisPwd);
        Mongo = new MongodbProxy(cfg.MongoUrl);

        TimerService.Ins!.AddTickTime(SaveIntervalMs, Save);

        _service = new HttpService(cfg.Host, cfg.Port);
        _service.Run();
    }

    public static async Task WaitClose()
    {
        if (_service != null)
        {
            await _service.Close();
        }
    }

    private static async void Save(long _)
    {
        try
        {
            await SaveAsync();
        }
        catch (Exception ex)
        {
            Log.Err("Save entity error:{0}", ex);
        }
    }

    private static async Task SaveAsync()
    {
        if (Interlocked.Exchange(ref _saveRunning, 1) != 0)
        {
            return;
        }

        // Dirty entries popped from the redis queue but not yet persisted or re-enqueued.
        // They must never be dropped: if anything below fails unexpectedly, push them back.
        var pending = new List<DirtyData>(_saveBatchSize);

        try
        {
            if (Redis == null)
            {
                throw new Exception("internal error! redis is nil");
            }

            if (Mongo == null)
            {
                throw new Exception("internal error! mongo is nil");
            }

            var dirtyItems = new List<(DirtyData Dirty, byte[] Data, string StoreKey, string DirtyFlagKey)>(_saveBatchSize);
            for (var i = 0; i < _saveBatchSize; i++)
            {
                var data = await Redis.PopList<DirtyData>(RedisHelp.EntityStoreMongodbList);
                if (data == null)
                {
                    break;
                }

                pending.Add(data);

                var storeKey = string.Format(RedisHelp.EntityStoreKey, data.Type, data.Guid);
                var dirtyFlagKey = string.Format(RedisHelp.EntityTickFlagKey, data.Type, data.Guid);

                var data1 = await Redis.GetData(storeKey);
                if (data1 == null)
                {
                    await Redis.DelData(dirtyFlagKey);
                    pending.Remove(data);
                    continue;
                }

                dirtyItems.Add((data, data1, storeKey, dirtyFlagKey));
            }

            foreach (var batch in dirtyItems.GroupBy(item => item.Dirty.Type))
            {
                var latestItems = new Dictionary<string, (DirtyData Dirty, byte[] Data, string StoreKey, string DirtyFlagKey)>();
                foreach (var item in batch)
                {
                    latestItems[item.Dirty.Guid] = item;
                }

                var updateItems = new List<BatchUpdateItem>(latestItems.Count);
                foreach (var item in latestItems.Values)
                {
                    var query = new DBQueryHelper();
                    query.Condition("Guid", item.Dirty.Guid);
                    var update = new UpdateDataHelper();
                    update.Set(MongoDB.Bson.Serialization.BsonSerializer.Deserialize<BsonDocument>(item.Data));
                    updateItems.Add(new BatchUpdateItem
                    {
                        Query = query.query().ToBson(),
                        Update = update.Data().ToBson()
                    });
                }

                var saved = false;
                try
                {
                    // BulkUpdate throws on failure, so treat any exception as a failed batch.
                    saved = await Mongo.BulkUpdate("game", batch.Key, updateItems, true);
                }
                catch (Exception ex)
                {
                    Log.Err("Save mongodb bulk update error for {0}: {1}", batch.Key, ex);
                }

                if (!saved)
                {
                    // Re-enqueue every popped entry of this type so no dirty entity is
                    // lost; duplicates are harmless, the next cycle dedups per guid.
                    foreach (var dirty in pending)
                    {
                        if (dirty.Type == batch.Key)
                        {
                            await Redis.PushList(RedisHelp.EntityStoreMongodbList, dirty);
                        }
                    }
                    pending.RemoveAll(dirty => dirty.Type == batch.Key);
                    continue;
                }

                foreach (var item in latestItems.Values)
                {
                    await Redis.DelData(item.DirtyFlagKey);
                    var latestData = await Redis.GetData(item.StoreKey);
                    if (latestData != null && !latestData.SequenceEqual(item.Data))
                    {
                        // Entity changed while we were saving: mark it dirty again.
                        await Redis.SetData(item.DirtyFlagKey, 1, 10 * 60 * 1000);
                        await Redis.PushList(RedisHelp.EntityStoreMongodbList, item.Dirty);
                    }
                }
                pending.RemoveAll(dirty => dirty.Type == batch.Key);
            }
        }
        catch (Exception ex)
        {
            Log.Err("SaveAsync:{0}", ex);

            // Best-effort re-enqueue of everything popped but not persisted, so no
            // dirty entity is silently lost. Note: a hard process crash between
            // PopList and the mongodb write can still drop entries; that is inherent
            // to the pop-first design and would need a processing-queue (RPOPLPUSH)
            // pattern to fully close.
            if (Redis != null)
            {
                foreach (var dirty in pending)
                {
                    try
                    {
                        await Redis.PushList(RedisHelp.EntityStoreMongodbList, dirty);
                    }
                    catch (Exception rex)
                    {
                        Log.Err("SaveAsync requeue failed for {0}: {1}", dirty.Guid, rex);
                    }
                }
            }
        }
        finally
        {
            Volatile.Write(ref _saveRunning, 0);
            TimerService.Ins!.AddTickTime(SaveIntervalMs, Save);
        }
    }
}
