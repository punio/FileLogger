# FileLogger  [![NuGet](https://img.shields.io/nuget/v/Punio.FileLogger.svg)](https://www.nuget.org/packages/Punio.FileLogger/) [![License: MIT](http://img.shields.io/badge/license-MIT-blue.svg?style=flat)](https://github.com/punio/FileLogger/blob/master/LICENSE)

File logger for [Microsoft.Extensions.Logging](https://www.nuget.org/packages/Microsoft.Extensions.Logging)

This log writer is simple and not fast.This for me.

# Functions

- Files switch by size

- Keep logs for the specified number of files

- Because it is a synchronous process, it may stop if I / O is slow


# Install
```
PM> Install-Package Punio.FileLogger
```

# Usage

## Configure appsettings.json
Set it below File in the Logging section.

```json
  "Logging": {
    "LogLevel": {
      "Default": "Debug"
    },
    "File": {
      "LogLevel": {
        "Default": "Debug",
        "MyApp.Services": "Trace"
      },
      "FileName": "test{0:d4}.log",
      "MaxFileSize": 10240, /* 10 kbyte */
      "RetainFileCount": 3,
      "LocalTime": true
    }
  }
```
```c#
await new HostBuilder()
    .ConfigureAppConfiguration((hostContext, configApp) =>
    {
        // ・・・
        configApp.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);
    })
    .ConfigureServices(services =>
    {
    })
    .ConfigureLogging((hostingContext, logging) =>
    {
        logging.AddConfiguration(hostingContext.Configuration.GetSection("Logging"));
        // ・・・
        logging.AddFileLogger();
    })
    .RunConsoleAsync();
```

## Configure in code
Or set on code.

```c#
        // ・・・
    .ConfigureLogging((hostingContext, logging) =>
    {
        // ・・・
        logging.AddFileLogger(config =>
        {
            config.OutputFolder = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule.FileName);
            config.FileName = "{0}.log";
            config.LogLevel.Default = LogLevel.Debug;
        });
    })
```

## Settings

With configuration reload enabled, the next batch uses the updated file settings for both writes and rotation. Logs already buffered can be written to the new destination.

`Logging:File:LogLevel` accepts `Default` and category rules. A matching File rule uses .NET's logging filter precedence. For categories without a matching File rule, `FileLoggerOptions.LogLevel.Default` acts as an additional minimum alongside the common logging settings.
| Key | Type | Default | Info
|---|---|---|---|
|OutputFolder|string|Where the exe is located|The directory for log files. It is created when the first batch is written.|
|FileName|string|{0:d2}.log|Specify the file name.```{0}``` will be replaced by counter.
|MaxFileSize|int|524288 (500kb)|Specify the maximum size of one file.If this size is exceeded, the file is rotated.Unit is byte.
|RetainFileCount|int|10|Maximum number of files to save."0" to "RetainFileCount-1" files can be created
|LocalTime|bool|false|The date and time to be output to the log is output in local time.


## Shutdown and diagnostics

Disposing the logging factory or provider stops new entries and drains queued and buffered logs in order. It waits up to five seconds for the writer. On timeout, pending batches are abandoned and an already-running file operation can finish in the background.

The `Punio-FileLogger` `EventSource` reports failures independently of file logging. Subscribe with an `EventListener` or collect the source with a .NET tracing tool.

| Event | Payload |
|---|---|
| `FileOperationFailed` (1) | `operation`, `path`, `affectedEntries`, `errorType`, `message` |
| `ShutdownTimedOut` (2) | `pendingEntries`, `timeoutMilliseconds` |

`affectedEntries` is the size of the batch whose write could not be confirmed. A partial write can leave some of those entries in the file. Rotation and configuration reload failures report zero entries. Later batches can proceed when the destination becomes writable again.

# Explanation

It uses the same alias `File` as other famous file loggers.But this logger is not so powerful.

This logger will save to a new file if the file size exceeds the specified value.The numerical value of the file name is 0, and the older the file, the larger the numerical value.

**For appsettings.json above**

![Files](./images/image01.jpg)


The output format is like this

```c#
_logger.LogWarning("Warning");
_logger.LogInformation("Information");
_logger.LogCritical("Critical");
_logger.LogDebug("Debug");
_logger.LogError("Error");
_logger.LogTrace("Trace");
```

    [W] 2019/10/03 02:01:06.296 Warning
    [I] 2019/10/03 02:01:06.304 Information
    [C] 2019/10/03 02:01:06.311 Critical
    [D] 2019/10/03 02:01:06.320 Debug
    [E] 2019/10/03 02:01:06.344 Error
    [T] 2019/10/03 02:01:06.344 Trace

Identifies the log type with the first 3 characters including brackets.Date and time and log string follow.
When there is an exception, a little exception information is also given.

    [E] 2019/10/03 02:01:08.343 Error
    System.Exception: Exception
    at Test.TestService.OnTimer() \TestService.cs:line 42


**If you set it with a familiar text editor, you will be able to send a fun life of log analysis**
![Editor](./images/image02.jpg)

## Behavior checks and performance

Run from the repository root with the .NET 10 SDK or later.

```sh
dotnet run --project FileLogger/BehaviorChecks -c Release
dotnet run --project FileLogger/BehaviorChecks -c Release -- check
dotnet run --project FileLogger/BehaviorChecks -c Release -- benchmark --entries 20000 --workers 4
```

The default command runs both. `check` covers the output format, timestamps, filtering, rotation, retention, configuration reload, output paths, I/O diagnostics, and shutdown. For an intentional behavior change, update the corresponding expectation alongside the implementation. The runner returns a nonzero exit code on a mismatch.

The benchmark warms up each case, then measures one producer and up to the requested number of concurrent producers. It reports how long the `ILogger` calls took and when the last line became observable in the file, including the logger's buffering delay and a short polling interval. It also reports process CPU time and managed bytes allocated per entry over that interval. It verifies entry counts and IDs, and uses a large file size limit to keep rotation out of ordinary runs. For comparisons, use the same Release command, workload, and machine. Each run uses a fresh temporary directory.
