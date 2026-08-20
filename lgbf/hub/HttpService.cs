using Google.Protobuf.Collections;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace hub;

public class HttpRsp(byte[]? data, int length, HttpResponse rsp)
{
    public byte[]? Data => data;
    public int Length => length;

    /*Microsoft.AspNetCore.Http.StatusCodes*/
    public ValueTask Response(int status, Dictionary<string, string> headers, byte[] buf, int bufLength = -1) {
        try {
            foreach (var h in headers) {
                rsp.Headers[h.Key] = h.Value;
            }
            rsp.StatusCode = status;
            // buf may come from a pool and be larger than the payload; never write the
            // padding bytes.
            var writeLen = bufLength < 0 ? buf.Length : Math.Min(bufLength, buf.Length);
            return rsp.Body.WriteAsync(buf.AsMemory(0, writeLen));

        } catch (Exception ex) {
            Log.Err("Response Exception:{0}", ex);
        }
        return ValueTask.CompletedTask;
    }
}

public class Startup {
    private static readonly byte[] EmptyBody = [];
    private static readonly double TickToMilliseconds = 1000.0 / Stopwatch.Frequency;

    // Hard cap on request bodies. The body buffer is allocated before reading, so an
    // unbounded Content-Length header would otherwise be a trivial OOM/DoS vector.
    // Game RPC payloads (protobuf envelopes) are far below 1MB.
    public const int MaxBodyLength = 1024 * 1024;

    public void ConfigureServices(IServiceCollection services) {
    }

    private static int _lCount = 0;
    private static long _receiveStatTick = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
    private static long _lastStatTick = Stopwatch.GetTimestamp();
    public void Configure(IApplicationBuilder app) {
        app.Run(async (context) =>
        {
            var begin = Stopwatch.GetTimestamp();

            var now = Stopwatch.GetTimestamp();
            if (now >= Volatile.Read(ref _receiveStatTick)) {
                var count = Interlocked.Exchange(ref _lCount, 0);
                var elapsed = (now - Volatile.Read(ref _lastStatTick)) * TickToMilliseconds;
                Log.Info("Connect statistics: {0} messages in {1} ms", count, (long)elapsed);
                Volatile.Write(ref _lastStatTick, now);
                Volatile.Write(ref _receiveStatTick, now + Stopwatch.Frequency);
            }
            
            Interlocked.Increment(ref _lCount);

            var segments = context.Request.Path.Value!.TrimStart('/').Split('/');
            var endpoint = segments.Length > 0 ? segments[0] : "unknown";

            Func<HttpRsp, Task>? cb = null;
            if (context.Request.Method == HttpMethods.Post)
            {
                HttpService.TryGetPostCallback(endpoint, out cb);
            }
            else if (context.Request.Method == HttpMethods.Options)
            {
                foreach (var h in HttpService.BuildCrossHeaders())
                {
                    context.Response.Headers[h.Key] = h.Value;
                }
                context.Response.StatusCode = StatusCodes.Status200OK;
                await context.Response.Body.WriteAsync(EmptyBody);
                return;
            }
            if (cb == null) {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            byte[]? buf = null;
            var bodyLength = 0;
            try {
                // Reject declared bodies that exceed the cap before allocating anything.
                if (context.Request.ContentLength > MaxBodyLength) {
                    context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    return;
                }

                // Read with a hard streaming cap so chunked/undeclared bodies cannot
                // grow the buffer without bound either.
                using (var body = new MemoryStream()) {
                    var tmp = ArrayPool<byte>.Shared.Rent(8192);
                    try {
                        int read;
                        while ((read = await context.Request.Body.ReadAsync(tmp.AsMemory(0, tmp.Length))) > 0) {
                            bodyLength += read;
                            if (bodyLength > MaxBodyLength) {
                                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                                return;
                            }
                            body.Write(tmp, 0, read);
                        }
                    } finally {
                        ArrayPool<byte>.Shared.Return(tmp);
                    }

                    if (bodyLength > 0) {
                        buf = ArrayPool<byte>.Shared.Rent(bodyLength);
                        body.GetBuffer().AsSpan(0, bodyLength).CopyTo(buf);
                    }
                }

                await cb(new HttpRsp(buf, bodyLength, context.Response));
            } catch (Exception ex) {
                Log.Err("process http req ex:{0}", ex);
            } finally {
                if (buf != null) {
                    ArrayPool<byte>.Shared.Return(buf);
                }

                var elapsed = (Stopwatch.GetTimestamp() - begin) * TickToMilliseconds;
                if (elapsed > 1000) {
                    Log.Err("Timeout: elapsed_ticks={0}", (long)elapsed);
                }
            }
        });
    }
}

public class HttpService
{
    // Concurrent so endpoints can still be registered safely after the server
    // started serving (Kestrel threads read this dictionary).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Func<HttpRsp, Task>> PostCb = new();

    private readonly int _port;
    private IHost? _h;

    public HttpService(string host, int port)
    {
        _port = port;
    }

    private static readonly Dictionary<string, string>  Headers = new Dictionary<string, string> { 
        { "Content-Type", "application/json; charset=utf-8" },
        { "Access-Control-Allow-Origin", "*" }, {"Access-Control-Allow-Headers", "XL-Token, Content-Type" },
        { "Access-Control-Allow-Methods", "POST, GET, OPTIONS"} 
    };
    public static Dictionary<string, string> BuildCrossHeaders()
    {
        return Headers;
    }
    
    public static void Post(string uri, Func<HttpRsp, Task> callback)
    {
        PostCb.TryAdd(uri, callback);
    }

    public static bool TryGetPostCallback(string uri, out Func<HttpRsp, Task>? cb)
    {
        return PostCb.TryGetValue(uri, out cb);
    }

    private void RunServerAsync()
    {
        try
        {
            var hostBuilder = new HostBuilder().ConfigureWebHostDefaults((webHostBuilder) => {
                webHostBuilder
                    .UseKestrel()
                    .ConfigureKestrel((context, options) => {
                        options.Limits.MaxConcurrentConnections = 16_384;
                        options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(120);
                        // Enforce the same cap Kestrel-side that the handler enforces
                        // before allocating, so oversized bodies are rejected early.
                        options.Limits.MaxRequestBodySize = Startup.MaxBodyLength;

                        options.ListenAnyIP(_port, (listenOptions) => {
                            listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
                        });

                    })
                    .UseContentRoot(Directory.GetCurrentDirectory())
                    .UseStartup<Startup>();
            });

            _h = hostBuilder.Build();
            _h.Run();
        }
        catch (Exception ex)
        {
            // Without this the failure was swallowed by the fire-and-forget task and
            // the server silently never came up (e.g. port already in use).
            Log.Err("HttpServer run failed on port {0}: {1}", _port, ex);
            throw;
        }
    }

    public void Run() {
        _ = Task.Factory.StartNew(RunServerAsync, TaskCreationOptions.LongRunning);
    }

    public async Task Close() {
        if (_h != null)
        {
            await _h.StopAsync();
        }
    }
}
