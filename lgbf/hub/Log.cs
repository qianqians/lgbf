using System.Diagnostics;
using System;

namespace hub;

public class Log
{
    private static readonly object SyncRoot = new();

    public enum EnLogMode
    {
        Trace = 0,
        Debug = 1,
        Info = 2,
        Warn = 3,
        Err = 4,
    }

    public static void Trace(string log, params object[] agrvs)
    {
        if (logMode > EnLogMode.Trace)
        {
            return;
        }
        Output(new StackFrame(1), TimerService.Tick, "trace", log, agrvs);
    }

    public static void Debug(string log, params object[] agrvs)
    {
        if (logMode > EnLogMode.Debug)
        {
            return;
        }
        Output(new System.Diagnostics.StackFrame(1), TimerService.Tick, "debug", log, agrvs);
    }

    public static void Info(string log, params object[] agrvs)
    {
        if (logMode > EnLogMode.Info)
        {
            return;
        }
        Output(new System.Diagnostics.StackFrame(1), TimerService.Tick, "info", log, agrvs);
    }

    public static void Warn(string log, params object[] agrvs)
    {
        if (logMode > EnLogMode.Warn)
        {
            return;
        }
        Output(new System.Diagnostics.StackFrame(1), TimerService.Tick, "warn", log, agrvs);
    }

    public static void Err(string log, params object[] agrvs)
    {
        Output(new System.Diagnostics.StackFrame(1), TimerService.Tick, "err", log, agrvs);
    }

    private static void Output(StackFrame sf, long tmptime, string level, string log, params object[] agrvs)
    {
        var startTime = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var time = startTime.AddMilliseconds(tmptime);

        // Format outside the file write and never let a bad format string (messages
        // containing literal braces are common in exception text) throw out of the
        // logger into business code.
        string message;
        if (agrvs is { Length: > 0 })
        {
            try
            {
                message = string.Format(log, agrvs);
            }
            catch (FormatException)
            {
                message = log;
            }
        }
        else
        {
            message = log;
        }

        lock (SyncRoot)
        {
            try
            {
                var realLogFile = $"{logPath}/{logFile}";
                if (!System.IO.File.Exists(realLogFile))
                {
                    var tmp = System.IO.File.Create(realLogFile);
                    tmp.Close();
                    fs = new (realLogFile, true)
                    {
                        AutoFlush = true
                    };
                }
                if (fs == null)
                {
                    fs = new (realLogFile, true)
                    {
                        AutoFlush = true
                    };
                }
                System.IO.FileInfo finfo = new(realLogFile);
                if (finfo.Length > 1024 * 1024 * 32)
                {
                    fs.Close();
                    // The rotation counter keeps names unique even when two rotations
                    // land in the same second (MoveTo onto an existing file throws).
                    var tmpfile = $"{realLogFile}.{time:yyyy_MM_dd_H_m_s}_{_rotateSeq++}";
                    finfo.MoveTo(tmpfile);
                    var tmp2 = System.IO.File.Create(realLogFile);
                    tmp2.Close();
                    fs = new (realLogFile, true)
                    {
                        AutoFlush = true
                    };
                }
                fs.WriteLine($"[{time}] [{level}] [{sf.GetMethod()?.DeclaringType?.FullName}] [{sf.GetMethod()?.Name}]:{message}");
            }
            catch (Exception ex)
            {
                // Logging must never take the process down.
                try
                {
                    Console.Error.WriteLine("Log output failed: {0}", ex);
                }
                catch
                {
                    // ignored
                }
            }
        }
    }

    public static void close()
    {
        fs?.Close();
    }

    private static StreamWriter? fs = null;
    private static int _rotateSeq = 0;
    public static EnLogMode logMode = EnLogMode.Debug;
    public static string logPath = Environment.CurrentDirectory;
    public static string logFile = "log.txt";
}
