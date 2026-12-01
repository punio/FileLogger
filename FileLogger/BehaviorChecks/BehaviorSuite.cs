using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace FileLogger.Checks;

internal static class BehaviorSuite
{
    public static async Task<bool> RunAsync(string root)
    {
        (string Name, Func<string, Task> Check)[] checks =
        [
            ("idle-timer", CheckIdleTimerAsync),
            ("format-utc", folder => CheckFormatAsync(folder, localTime: false)),
            ("format-local", folder => CheckFormatAsync(folder, localTime: true)),
            ("format-custom-culture", CheckCustomCultureFormatAsync),
            ("concurrent-logging", CheckConcurrentLoggingAsync),
            ("logging-during-write", CheckLoggingDuringWriteAsync),
            ("rotation", CheckRotationAsync),
            ("fixed-filename", CheckFixedFileNameAsync),
            ("category-filter", CheckCategoryFilterAsync),
            ("category-cache-reload", CheckCategoryCacheReloadAsync),
            ("code-filter", CheckCodeFilterAsync),
            ("settings-reload", CheckReloadAsync),
            ("create-directory", CheckCreateDirectoryAsync),
            ("directory-failure-diagnostic", folder => CheckIoFailureAsync(folder, blockDirectory: true)),
            ("write-failure-diagnostic", folder => CheckIoFailureAsync(folder, blockDirectory: false)),
            ("default-options", CheckDefaultOptionsAsync),
            ("shutdown", CheckShutdownAsync),
            ("shutdown-queued", folder => CheckShutdownDuringWriteAsync(folder, waitForTimeout: false)),
            ("shutdown-timeout", folder => CheckShutdownDuringWriteAsync(folder, waitForTimeout: true))
        ];

        Console.WriteLine("Behavior checks");
        var passed = 0;
        foreach (var (name, check) in checks)
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            try
            {
                await check(folder);
                Console.WriteLine($"  PASS {name}");
                passed++;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"  FAIL {name}: {exception.Message}");
            }
        }

        Console.WriteLine($"  {passed}/{checks.Length} passed");
        return passed == checks.Length;
    }

    private static async Task CheckIdleTimerAsync(string folder)
    {
        var options = new FileLoggerOptions { OutputFolder = folder };
        // Initialize shared runtime services before comparing the process-wide timer count.
        using (new FileLoggerProvider(options))
        {
        }
        var initialTimers = Timer.ActiveCount;
        using var provider = new FileLoggerProvider(options);
        Require(Timer.ActiveCount == initialTimers, "An idle FileLogger started a timer.");

        var logger = provider.CreateLogger("IdleTimer");
        var path = Path.Combine(folder, "00.log");
        logger.LogInformation("first-burst");
        await LogFiles.WaitForLineEndingAsync(path, "first-burst");
        Require(Timer.ActiveCount == initialTimers, "The timer remained active after writing the first batch.");

        await Task.Delay(650);
        logger.LogInformation("second-burst");
        await LogFiles.WaitForLineEndingAsync(path, "second-burst");
        Require(Timer.ActiveCount == initialTimers, "The timer remained active after resuming from idle.");
    }

    private static async Task CheckFormatAsync(string folder, bool localTime)
    {
        using var factory = CreateFactory(folder, options =>
        {
            options.LocalTime = localTime;
            options.LogLevel.Default = LogLevel.Debug;
        });
        var logger = factory.CreateLogger("category-marker");
        var start = DateTime.UtcNow.AddMilliseconds(-1);
        using (logger.BeginScope("scope-marker"))
        {
            logger.LogTrace("trace-disabled");
            logger.LogDebug("debug");
            logger.LogInformation(new EventId(42, "event-marker"), "value={Value}", 47);
            logger.LogWarning("warning");
            logger.LogError(new InvalidOperationException("outer message", new ArgumentException("inner message")), "error");
            logger.LogCritical("critical");
            logger.Log(LogLevel.None, "none-disabled");
        }
        var end = DateTime.UtcNow;

        var path = Path.Combine(folder, "00.log");
        await LogFiles.WaitForLineEndingAsync(path, "critical");
        using var reader = new StringReader(LogFiles.Read(path));
        var earliest = localTime ? start.ToLocalTime() : start;
        var latest = localTime ? end.ToLocalTime() : end;
        var expected = new (char Level, string Message)[]
        {
            ('D', "debug"), ('I', "value=47"), ('W', "warning"), ('E', "error"), ('C', "critical")
        };
        foreach (var (level, message) in expected)
        {
            var line = reader.ReadLine();
            Require(line is { Length: >= 30 } && line.StartsWith($"[{level}] ", StringComparison.Ordinal) &&
                line[27..] == $" : {message}", $"Unexpected line for {message}: '{line}'.");
            var timestamp = DateTime.ParseExact(line!.AsSpan(4, 23), "yyyy/MM/dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
            Require(timestamp >= earliest && timestamp <= latest, $"Unexpected timestamp for {message}: {timestamp:O}.");

            if (level == 'E')
            {
                Require(reader.ReadLine() == "System.InvalidOperationException: outer message" &&
                    reader.ReadLine() == "inner message" && reader.ReadLine() == "", "Exception lines differ.");
            }
        }

        Require(reader.ReadLine() is null, "An unexpected extra log line was written.");
    }

    private static async Task CheckCustomCultureFormatAsync(string folder)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.DateTimeFormat.DateSeparator = new string('日', 48);
        culture.DateTimeFormat.TimeSeparator = "時";
        CultureInfo.CurrentCulture = culture;
        try
        {
            using var provider = new FileLoggerProvider(new FileLoggerOptions { OutputFolder = folder });
            var time = new DateTime(2026, 1, 2, 3, 4, 5, 678, DateTimeKind.Utc);
            const string multiline = "日本語と🙂\nnext\r\nlast";
            const string done = "format-complete";

            provider.WriteLog(new LogEntry { Level = (LogLevel)123, Time = time, Text = multiline });
            provider.WriteLog(new LogEntry { Level = LogLevel.Trace, Time = time, Text = null });
            provider.WriteLog(new LogEntry { Level = LogLevel.None, Time = time, Text = done });

            var path = Path.Combine(folder, "00.log");
            await LogFiles.WaitForLineEndingAsync(path, done);
            var timestamp = time.ToString("yyyy/MM/dd HH:mm:ss.fff", culture);
            var expected = $"[1] {timestamp} : {multiline}{Environment.NewLine}" +
                $"[T] {timestamp} : {Environment.NewLine}" +
                $"[N] {timestamp} : {done}{Environment.NewLine}";
            Require(LogFiles.Read(path) == expected, "Custom timestamp, record prefix, or message text changed.");
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    private static async Task CheckConcurrentLoggingAsync(string folder)
    {
        const int count = 2_000;
        const string done = "concurrent-complete";
        using var factory = CreateFactory(folder);
        var logger = factory.CreateLogger("Concurrent");
        Parallel.For(0, count, index => logger.LogInformation("concurrent-{Index}", index));
        logger.LogInformation("{Marker}", done);
        var path = Path.Combine(folder, "00.log");
        await LogFiles.WaitForLineEndingAsync(path, done);

        var lines = LogFiles.Read(path).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var messages = lines.Select(line => line.Split(" : ", 2)[^1]).ToHashSet(StringComparer.Ordinal);
        var expected = Enumerable.Range(0, count).Select(index => $"concurrent-{index}").Append(done);
        Require(lines.Length == count + 1 && messages.SetEquals(expected),
            $"Expected {count} distinct concurrent entries and a completion line. Found {lines.Length} lines.");
    }

    private static async Task CheckLoggingDuringWriteAsync(string folder)
    {
        var writerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalCulture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new PausedTimestampCulture(writerStarted, resumeWriter);
        try
        {
            using var factory = CreateFactory(folder, options => options.MaxFileSize = 100);
            var logger = factory.CreateLogger("LoggingDuringWrite");
            var before = $"before-write-pause {new string('x', 100)}";
            const string during = "accepted-during-write";
            Task submit;
            bool acceptedWhilePaused;
            try
            {
                logger.LogInformation("{Message}", before);
                await writerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                submit = Task.Run(() => logger.LogInformation("{Message}", during));
                acceptedWhilePaused = await Task.WhenAny(submit, Task.Delay(TimeSpan.FromSeconds(2))) == submit;
                if (acceptedWhilePaused)
                {
                    // Allow the next 500 ms buffer to complete while the first batch is still writing.
                    await Task.Delay(650);
                }
            }
            finally
            {
                resumeWriter.TrySetResult();
            }

            await submit.WaitAsync(TimeSpan.FromSeconds(5));
            await LogFiles.WaitForLineEndingAsync(Path.Combine(folder, "00.log"), during);
            Require(acceptedWhilePaused, "The ILogger call waited for the writer to resume.");
            Require(LogFiles.Read(Path.Combine(folder, "01.log")).Contains(before, StringComparison.Ordinal),
                "The first batch was not written and rotated before the second batch.");
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    private static async Task CheckRotationAsync(string folder)
    {
        const int limit = 100;
        using var factory = CreateFactory(folder, options =>
        {
            options.FileName = "app-{0:d3}.log";
            options.MaxFileSize = limit;
            options.RetainFileCount = 3;
        });
        var logger = factory.CreateLogger("Rotation");
        string PathFor(int index) => Path.Combine(folder, $"app-{index:d3}.log");
        var active = PathFor(0);
        File.WriteAllText(active, new string('s', limit - Environment.NewLine.Length) + Environment.NewLine);
        var payload = new string('x', limit);
        for (var index = 0; index < 4; index++)
        {
            var message = $"rotation-{index} {payload}";
            logger.LogInformation("{Message}", message);
            await LogFiles.WaitForLineEndingAsync(active, message);
            if (index == 0)
            {
                Require(new FileInfo(active).Length > limit && !File.Exists(PathFor(1)),
                    "Expected the file at the size limit to receive one more batch before rotation.");
            }
        }

        Require(LogFiles.Read(active).Contains("rotation-3", StringComparison.Ordinal) &&
            LogFiles.Read(PathFor(1)).Contains("rotation-2", StringComparison.Ordinal) &&
            LogFiles.Read(PathFor(2)).Contains("rotation-1", StringComparison.Ordinal),
            "Rotation did not preserve the newest entries in order.");
        Require(Directory.GetFiles(folder, "*.log").Length == 3, "Retention did not limit the file count to three.");
    }

    private static async Task CheckFixedFileNameAsync(string folder)
    {
        using var factory = CreateFactory(folder, options =>
        {
            options.FileName = "fixed.log";
            options.MaxFileSize = 100;
        });
        var logger = factory.CreateLogger("FixedFileName");
        var path = Path.Combine(folder, "fixed.log");
        var first = $"first-fixed {new string('x', 100)}";
        logger.LogInformation("{Message}", first);
        await LogFiles.WaitForLineEndingAsync(path, first);
        logger.LogInformation("second-fixed");
        await LogFiles.WaitForLineEndingAsync(path, "second-fixed");
        Require(!LogFiles.Read(path).Contains(first, StringComparison.Ordinal) &&
            Directory.GetFiles(folder).Length == 1, "Expected rotation of a fixed name to replace the existing log.");
    }

    private static async Task CheckCategoryFilterAsync(string folder)
    {
        using var configuration = new ConfigurationManager();
        configuration["Logging:File:OutputFolder"] = folder;
        configuration["Logging:LogLevel:Default"] = "Error";
        configuration["Logging:File:LogLevel:Default"] = "Warning";
        configuration["Logging:File:LogLevel:Checks.Verbose"] = "Debug";
        configuration["Logging:File:LogLevel:Checks.Verbose.Secret"] = "None";
        using var factory = LoggerFactory.Create(builder =>
            builder.AddConfiguration(configuration.GetSection("Logging")).AddFileLogger().AddFileLogger());
        var verbose = factory.CreateLogger("Checks.Verbose.Worker");
        var other = factory.CreateLogger("Checks.Other");
        var secret = factory.CreateLogger("Checks.Verbose.Secret.Worker");
        Require(verbose.IsEnabled(LogLevel.Debug) && !other.IsEnabled(LogLevel.Debug) &&
            other.IsEnabled(LogLevel.Warning) && !secret.IsEnabled(LogLevel.Critical) &&
            !verbose.IsEnabled(LogLevel.None), "File default and category-specific levels did not take precedence.");

        verbose.LogDebug("category-debug");
        other.LogDebug("unrelated-debug");
        secret.LogCritical("secret-critical");
        other.LogWarning("category-warning");
        var path = Path.Combine(folder, "00.log");
        await LogFiles.WaitForLineEndingAsync(path, "category-warning");
        var text = LogFiles.Read(path);
        Require(text.Split(Environment.NewLine).Count(line => line.EndsWith(" : category-debug", StringComparison.Ordinal)) == 1 &&
            !text.Contains("unrelated-debug", StringComparison.Ordinal) && !text.Contains("secret-critical", StringComparison.Ordinal),
            "File filters did not write exactly the permitted entries.");

        configuration["Logging:File:LogLevel:Default"] = "Information";
        configuration["Logging:File:LogLevel:Checks.Verbose"] = null;
        ((IConfigurationRoot)configuration).Reload();
        Require(!verbose.IsEnabled(LogLevel.Debug) && verbose.IsEnabled(LogLevel.Information) &&
            other.IsEnabled(LogLevel.Information), "The existing loggers kept their old levels after reload.");
        verbose.LogDebug("removed-rule-debug");
        other.LogInformation("updated-default");
        await LogFiles.WaitForLineEndingAsync(path, "updated-default");
        Require(!LogFiles.Read(path).Contains("removed-rule-debug", StringComparison.Ordinal), "The removed rule still wrote Debug.");
    }

    private static async Task CheckCodeFilterAsync(string folder)
    {
        var directFolder = Directory.CreateDirectory(Path.Combine(folder, "direct")).FullName;
        var options = new FileLoggerOptions { OutputFolder = directFolder };
        options.LogLevel.Default = LogLevel.Warning;
        using (var provider = new FileLoggerProvider(options))
        {
            var logger = provider.CreateLogger("Checks.Direct");
            Require(!logger.IsEnabled(LogLevel.Information) && logger.IsEnabled(LogLevel.Warning),
                "Direct providers must apply the configured default level.");
            logger.LogInformation("direct-filtered");
            logger.LogWarning("direct-warning");
            var path = Path.Combine(directFolder, "00.log");
            await LogFiles.WaitForLineEndingAsync(path, "direct-warning");
            Require(!LogFiles.Read(path).Contains("direct-filtered", StringComparison.Ordinal), "The direct provider wrote a filtered entry.");
        }

        using var factory = LoggerFactory.Create(builder => builder
            .SetMinimumLevel(LogLevel.Trace)
            .AddFileLogger(configure =>
            {
                configure.OutputFolder = folder;
                configure.LogLevel.Default = LogLevel.Warning;
            })
            .AddFilter<FileLoggerProvider>("Checks.*.Worker", LogLevel.Debug));
        var matching = factory.CreateLogger("checks.Verbose.Worker");
        var other = factory.CreateLogger("Checks.Verbose.Controller");
        Require(matching.IsEnabled(LogLevel.Debug) && !other.IsEnabled(LogLevel.Information),
            "The File filter must override the code default only for matching categories.");
        matching.LogDebug("wildcard-debug");
        other.LogInformation("code-filtered");
        other.LogWarning("code-warning");
        var output = Path.Combine(folder, "00.log");
        await LogFiles.WaitForLineEndingAsync(output, "code-warning");
        var text = LogFiles.Read(output);
        Require(text.Contains("wildcard-debug", StringComparison.Ordinal) && !text.Contains("code-filtered", StringComparison.Ordinal),
            "The programmatic File filter did not write the expected entries.");
    }

    private static async Task CheckCategoryCacheReloadAsync(string folder)
    {
        using var configuration = new ConfigurationManager();
        configuration["Logging:File:OutputFolder"] = folder;
        configuration["Logging:File:LogLevel:Cache.First"] = "Debug";
        using var factory = LoggerFactory.Create(builder => builder
            .SetMinimumLevel(LogLevel.Trace)
            .AddConfiguration(configuration.GetSection("Logging"))
            .AddFileLogger());
        var first = factory.CreateLogger("Cache.First.Child");
        var second = factory.CreateLogger("Cache.Second.Child");
        Require(first.IsEnabled(LogLevel.Debug) && !second.IsEnabled(LogLevel.Debug),
            "The original category rules did not enable only the first logger.");
        first.LogDebug("before-first");
        second.LogDebug("before-second");
        second.LogInformation("before-cache-reload");
        var path = Path.Combine(folder, "00.log");
        await LogFiles.WaitForLineEndingAsync(path, "before-cache-reload");

        configuration["Logging:File:LogLevel:Cache.First"] = null;
        configuration["Logging:File:LogLevel:Cache.Second"] = "Debug";
        ((IConfigurationRoot)configuration).Reload();
        Require(!first.IsEnabled(LogLevel.Debug) && second.IsEnabled(LogLevel.Debug),
            "An existing logger reused a positive or negative category match after reload.");
        first.LogDebug("after-first");
        second.LogDebug("after-second");
        second.LogInformation("after-cache-reload");
        await LogFiles.WaitForLineEndingAsync(path, "after-cache-reload");
        var text = LogFiles.Read(path);
        Require(text.Contains("before-first", StringComparison.Ordinal) && text.Contains("after-second", StringComparison.Ordinal) &&
            !text.Contains("before-second", StringComparison.Ordinal) && !text.Contains("after-first", StringComparison.Ordinal),
            "The file did not reflect the updated category rules.");
    }

    private static async Task CheckReloadAsync(string folder)
    {
        var newFolder = Directory.CreateDirectory(Path.Combine(folder, "updated")).FullName;
        using var configuration = new ConfigurationManager();
        configuration["Logging:File:OutputFolder"] = folder;
        configuration["Logging:File:MaxFileSize"] = "100";
        using var factory = LoggerFactory.Create(builder =>
            builder.AddConfiguration(configuration.GetSection("Logging")).AddFileLogger());
        var logger = factory.CreateLogger("Reload");
        var initialPath = Path.Combine(folder, "00.log");
        var before = $"before-reload {new string('x', 100)}";
        logger.LogInformation("{Message}", before);
        await LogFiles.WaitForLineEndingAsync(initialPath, before);
        var originalContents = LogFiles.Read(initialPath);

        var newPath = Path.Combine(newFolder, "updated-0.log");
        var newBackup = Path.Combine(newFolder, "updated-1.log");
        var existing = new string('y', 90);
        File.WriteAllText(newPath, existing);
        File.WriteAllText(newBackup, "too-old");
        configuration["Logging:File:OutputFolder"] = newFolder;
        configuration["Logging:File:FileName"] = "updated-{0}.log";
        configuration["Logging:File:MaxFileSize"] = "80";
        configuration["Logging:File:RetainFileCount"] = "2";
        configuration["Logging:File:LogLevel:Default"] = "Warning";
        ((IConfigurationRoot)configuration).Reload();

        Require(!logger.IsEnabled(LogLevel.Information), "The new log level was not applied.");
        logger.LogWarning("after-reload");
        await LogFiles.WaitForLineEndingAsync(newPath, "after-reload");
        Require(LogFiles.Read(initialPath) == originalContents && !File.Exists(Path.Combine(folder, "01.log")),
            "The old destination was modified after reload.");
        Require(LogFiles.Read(newBackup) == existing && Directory.GetFiles(newFolder).Length == 2,
            "Rotation did not use the new destination, file size, and retention count.");

        configuration["Logging:File:FileName"] = "broken-{";
        ((IConfigurationRoot)configuration).Reload();
        logger.LogWarning("after-invalid-template");
        await LogFiles.WaitForLineEndingAsync(newPath, "after-invalid-template");
        configuration["Logging:File:FileName"] = "third-{0}.log";
        ((IConfigurationRoot)configuration).Reload();
        logger.LogWarning("after-template-repaired");
        await LogFiles.WaitForLineEndingAsync(Path.Combine(newFolder, "third-0.log"), "after-template-repaired");
    }

    private static async Task CheckCreateDirectoryAsync(string folder)
    {
        var destination = Path.Combine(folder, "missing", "nested");
        using var factory = CreateFactory(destination);
        Require(!Directory.Exists(destination), "The directory was created before the first write.");
        factory.CreateLogger("CreateDirectory").LogError("first-entry");
        await LogFiles.WaitForLineEndingAsync(Path.Combine(destination, "00.log"), "first-entry");
    }

    private static async Task CheckIoFailureAsync(string folder, bool blockDirectory)
    {
        var destination = Path.Combine(folder, "logs");
        var path = Path.Combine(destination, "00.log");
        var operation = blockDirectory ? "CreateDirectory" : "Write";
        if (blockDirectory)
        {
            File.WriteAllText(destination, "blocks directory creation");
        }
        else
        {
            Directory.CreateDirectory(path);
        }

        using var diagnostics = new FileLoggerEvents();
        using var factory = CreateFactory(destination);
        var logger = factory.CreateLogger("IoFailure");
        logger.LogError("failed-entry");
        Require(await LogFiles.WaitUntilAsync(() => diagnostics.Events.Any(entry => entry.EventId == 1), TimeSpan.FromSeconds(10)),
            $"No diagnostic was emitted for {operation}.");
        var failure = diagnostics.Events.Single(entry => entry.EventId == 1);
        Require(failure.Payload is [string actualOperation, string actualPath, 1, string errorType, string message] &&
            actualOperation == operation && actualPath == path && errorType.Length > 0 && message.Length > 0,
            "The diagnostic did not identify the operation, path, affected entry, and error.");

        if (blockDirectory)
        {
            File.Delete(destination);
        }
        else
        {
            Directory.Delete(path);
        }
        logger.LogError("after-recovery");
        await LogFiles.WaitForLineEndingAsync(path, "after-recovery");
        Require(!LogFiles.Read(path).Contains("failed-entry", StringComparison.Ordinal),
            "The failed batch was written again after recovery.");
    }

    private static Task CheckDefaultOptionsAsync(string _)
    {
        var options = new FileLoggerOptions();
        Require(options.OutputFolder == Path.GetDirectoryName(Environment.ProcessPath),
            "The default output directory differs from the process executable's directory.");
        Require(options.FileName == "{0:d2}.log" && options.MaxFileSize == 512 * 1024 &&
            options.RetainFileCount == 10 && !options.LocalTime && options.LogLevel.Default == LogLevel.Information,
            "The default file name, size, retention, time zone, or log level changed.");
        return Task.CompletedTask;
    }

    private static Task CheckShutdownAsync(string folder)
    {
        using (var factory = CreateFactory(folder))
        {
            var logger = factory.CreateLogger("Shutdown");
            logger.LogInformation("before-last");
            logger.LogCritical("pending-at-shutdown");
        }

        var text = LogFiles.Read(Path.Combine(folder, "00.log"));
        Require(text.Contains("before-last", StringComparison.Ordinal) &&
            text.EndsWith("pending-at-shutdown" + Environment.NewLine, StringComparison.Ordinal),
            "LoggerFactory.Dispose returned before the last entries were written.");
        return Task.CompletedTask;
    }

    private static async Task CheckShutdownDuringWriteAsync(string folder, bool waitForTimeout)
    {
        var writerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalCulture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new PausedTimestampCulture(writerStarted, resumeWriter);
        try
        {
            using var diagnostics = new FileLoggerEvents();
            using var provider = new FileLoggerProvider(new FileLoggerOptions { OutputFolder = folder });
            var logger = provider.CreateLogger("ShutdownDuringWrite");
            Task<TimeSpan> closing;
            try
            {
                logger.LogInformation("in-flight");
                await writerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                logger.LogInformation("queued-batch");
                await Task.Delay(650);
                logger.LogCritical("pending-at-shutdown");
                var closingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                closing = Task.Run(() =>
                {
                    var elapsed = Stopwatch.StartNew();
                    closingStarted.SetResult();
                    provider.Dispose();
                    return elapsed.Elapsed;
                });
                await closingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (waitForTimeout)
                {
                    var elapsed = await closing.WaitAsync(TimeSpan.FromSeconds(8));
                    Require(elapsed >= TimeSpan.FromSeconds(4.5) &&
                        diagnostics.Events.Single(entry => entry.EventId == 2).Payload is [3L, 5_000L],
                        "Shutdown did not report the timeout and the three unresolved entries.");
                }
                else
                {
                    Require(await Task.WhenAny(closing, Task.Delay(150)) != closing,
                        "Dispose returned while the writer was still blocked.");
                }
            }
            finally
            {
                resumeWriter.TrySetResult();
            }

            await closing.WaitAsync(TimeSpan.FromSeconds(5));
            logger.LogCritical("after-dispose");
            var path = Path.Combine(folder, "00.log");
            await LogFiles.WaitForLineEndingAsync(path, "in-flight");
            var text = LogFiles.Read(path);
            var first = text.IndexOf("in-flight", StringComparison.Ordinal);
            var queued = text.IndexOf("queued-batch", StringComparison.Ordinal);
            var pending = text.IndexOf("pending-at-shutdown", StringComparison.Ordinal);
            if (waitForTimeout)
            {
                Require(queued < 0 && pending < 0, "Queued entries were written after the timeout.");
            }
            else
            {
                Require(first >= 0 && first < queued && queued < pending, "Shutdown did not drain the batches in order.");
            }
            Require(!text.Contains("after-dispose", StringComparison.Ordinal), "A log was accepted after disposal.");
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    private static ILoggerFactory CreateFactory(string folder, Action<FileLoggerOptions>? configure = null) =>
        LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddFileLogger(options =>
        {
            options.OutputFolder = folder;
            configure?.Invoke(options);
        }));

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class PausedTimestampCulture(TaskCompletionSource writerStarted, TaskCompletionSource resumeWriter)
        : CultureInfo("")
    {
        public override object? GetFormat(Type? formatType)
        {
            // FileLogger formats the DateTime inside WriteCore, after it opens the file.
            if (formatType == typeof(DateTimeFormatInfo) && writerStarted.TrySetResult())
            {
                resumeWriter.Task.Wait(TimeSpan.FromSeconds(10));
            }

            return base.GetFormat(formatType);
        }
    }

    private sealed class FileLoggerEvents : EventListener
    {
        public ConcurrentQueue<EventWrittenEventArgs> Events { get; } = new();

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "Punio-FileLogger")
            {
                EnableEvents(eventSource, EventLevel.Warning);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData) => Events.Enqueue(eventData);
    }
}
