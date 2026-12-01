using System.Diagnostics;

namespace FileLogger.Checks;

internal static class LogFiles
{
    public static StreamReader OpenReader(string path) =>
        new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

    public static string Read(string path)
    {
        try
        {
            using var reader = OpenReader(path);
            return reader.ReadToEnd();
        }
        catch (FileNotFoundException)
        {
            return "";
        }
        catch (DirectoryNotFoundException)
        {
            return "";
        }
    }

    public static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed >= timeout)
            {
                return false;
            }

            await Task.Delay(10);
        }

        return true;
    }

    public static async Task WaitForLineEndingAsync(string path, string message)
    {
        if (!await WaitUntilAsync(
                () => Read(path).Contains(message + Environment.NewLine, StringComparison.Ordinal),
                TimeSpan.FromSeconds(10)))
        {
            throw new InvalidOperationException($"Timed out waiting for '{message}' in {Path.GetFileName(path)}.");
        }
    }
}
