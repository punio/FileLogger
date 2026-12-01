using System.Globalization;
using System.Runtime.InteropServices;

namespace FileLogger.Checks;

internal static class Program
{
    private const int DefaultEntries = 20_000;
    private const int DefaultWorkers = 4;
    private const string Usage = "Usage: BehaviorChecks [all|check|benchmark] [--entries <count>] [--workers <count>]";

    private static async Task<int> Main(string[] args)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine(Usage);
            return 0;
        }

        var mode = args.Length == 0 ? "all" : args[0];
        if (mode is not ("all" or "check" or "benchmark"))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        var entries = DefaultEntries;
        var workers = DefaultWorkers;
        for (var i = 1; i < args.Length; i += 2)
        {
            if (mode == "check" || i + 1 >= args.Length ||
                !int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0)
            {
                Console.Error.WriteLine(Usage);
                return 2;
            }

            switch (args[i])
            {
                case "--entries":
                    entries = value;
                    break;
                case "--workers":
                    workers = value;
                    break;
                default:
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }

        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var workspace = Directory.CreateTempSubdirectory("FileLogger-checks-");
        try
        {
            Console.WriteLine($"{RuntimeInformation.FrameworkDescription} | {RuntimeInformation.OSDescription} | {RuntimeInformation.ProcessArchitecture} | {Environment.ProcessorCount} logical CPUs");
            var passed = true;
            if (mode is "all" or "check")
            {
                passed = await BehaviorSuite.RunAsync(workspace.FullName);
            }

            if (mode is "all" or "benchmark")
            {
                passed &= await Benchmarks.RunAsync(workspace.FullName, entries, workers);
            }

            return passed ? 0 : 1;
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }
}
