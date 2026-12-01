using System.Collections;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace FileLogger.Checks;

internal static class Benchmarks
{
    private const string EntryPrefix = "benchmark-entry ";
    private const string Completion = "benchmark-complete";
    private static readonly TimeSpan FileTimeout = TimeSpan.FromSeconds(10);

    public static async Task<bool> RunAsync(string root, int entries, int workers)
    {
        Console.WriteLine($"Benchmark ({entries:N0} entries per run)");
        var parallelWorkers = Math.Min(entries, workers);
        var workerCounts = parallelWorkers == 1 ? new[] { 1 } : new[] { 1, parallelWorkers };
        var passed = true;
        foreach (var workerCount in workerCounts)
        {
            var warmup = await MeasureAsync(root, "warmup", Math.Min(entries, 1_000), workerCount);
            if (!warmup.Succeeded)
            {
                Console.Error.WriteLine($"  Warm-up failed ({workerCount} workers).");
                Print(warmup, workerCount);
                passed = false;
                continue;
            }

            var result = await MeasureAsync(root, "benchmark", entries, workerCount);
            Print(result, workerCount);
            passed &= result.Succeeded;
        }

        return passed;
    }

    private static async Task<Result> MeasureAsync(string root, string name, int entries, int workers)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, $"{name}-{workers}")).FullName;
        using var factory = LoggerFactory.Create(builder => builder.AddFileLogger(options =>
        {
            options.OutputFolder = folder;
            options.FileName = "benchmark-{0}.log";
            options.MaxFileSize = int.MaxValue;
        }));
        var logger = factory.CreateLogger("Benchmark");
        var path = Path.Combine(folder, "benchmark-0.log");
        using var process = Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        var bytesBefore = GC.GetTotalAllocatedBytes(precise: true);
        var elapsed = Stopwatch.StartNew();
        if (workers == 1)
        {
            WriteRange(0, entries);
        }
        else
        {
            Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, worker =>
            {
                var start = (int)((long)entries * worker / workers);
                var end = (int)((long)entries * (worker + 1) / workers);
                WriteRange(start, end);
            });
        }

        var submit = elapsed.Elapsed;
        logger.LogInformation("{Marker}", Completion);
        var completed = await LogFiles.WaitUntilAsync(() => HasCompletionLine(path), FileTimeout);
        var written = elapsed.Elapsed;
        var allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - bytesBefore;
        var cpuTime = process.TotalProcessorTime - cpuBefore;
        var (records, unique, unexpected) = CountRecords(path, entries);
        return new Result(entries, records, unique, unexpected, completed, submit, written, allocatedBytes, cpuTime);

        void WriteRange(int start, int end)
        {
            for (var index = start; index < end; index++)
            {
                logger.LogInformation(EntryPrefix + "{Index}", index);
            }
        }
    }

    private static bool HasCompletionLine(string path)
    {
        try
        {
            using var reader = LogFiles.OpenReader(path);
            var stream = reader.BaseStream;
            stream.Seek(Math.Max(0, stream.Length - 256), SeekOrigin.Begin);
            return reader.ReadToEnd().Contains(Completion + Environment.NewLine, StringComparison.Ordinal);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    private static (int Records, int Unique, int Unexpected) CountRecords(string path, int entries)
    {
        if (!File.Exists(path))
        {
            return (0, 0, 0);
        }

        using var reader = LogFiles.OpenReader(path);
        var seen = new BitArray(entries);
        var records = 0;
        var unique = 0;
        var unexpected = 0;
        while (reader.ReadLine() is { } line)
        {
            if (line.EndsWith(Completion, StringComparison.Ordinal))
            {
                continue;
            }

            var offset = line.IndexOf(EntryPrefix, StringComparison.Ordinal);
            if (offset < 0 ||
                !int.TryParse(line.AsSpan(offset + EntryPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
                index >= entries)
            {
                unexpected++;
                continue;
            }

            records++;
            if (!seen[index])
            {
                seen[index] = true;
                unique++;
            }
        }

        return (records, unique, unexpected);
    }

    private static void Print(Result result, int workers)
    {
        var status = result.Completed ? (result.Succeeded ? "OK" : "MISMATCH") : "TIMEOUT";
        Console.WriteLine($"  {workers} worker(s) [{status}] | records {result.Records:N0}/{result.Entries:N0}, unique {result.Unique:N0}, unexpected {result.Unexpected:N0}");
        Console.WriteLine($"    ILogger calls: {result.Submit.TotalMilliseconds:N2} ms ({result.Entries / result.Submit.TotalSeconds:N0} calls/s)");
        Console.WriteLine($"    File observed: {result.Written.TotalMilliseconds:N2} ms ({result.Records / result.Written.TotalSeconds:N0} records/s, {(result.Written - result.Submit).TotalMilliseconds:N2} ms after calls)");
        Console.WriteLine($"    Process CPU: {result.CpuTime.TotalMilliseconds:N2} ms | Managed allocations: {result.AllocatedBytes / (double)result.Entries:N2} B/entry");
    }

    private sealed record Result(int Entries, int Records, int Unique, int Unexpected, bool Completed,
        TimeSpan Submit, TimeSpan Written, long AllocatedBytes, TimeSpan CpuTime)
    {
        public bool Succeeded => Completed && Records == Entries && Unique == Entries && Unexpected == 0;
    }
}
