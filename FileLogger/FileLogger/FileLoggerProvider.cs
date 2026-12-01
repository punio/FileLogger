using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FileLogger
{
	[Microsoft.Extensions.Logging.ProviderAlias(FileLoggerProvider.Alias)]
	public class FileLoggerProvider : LoggerProvider
	{
		private const string Alias = "File";
		private const int BatchIntervalMilliseconds = 500;
		private const int ShutdownTimeoutMilliseconds = 5_000;
		private static readonly string ProviderName = typeof(FileLoggerProvider).FullName;
		private volatile FileLoggerOptions _settings;
		private readonly IOptionsMonitor<LoggerFilterOptions> _filterOptions;
		private CategoryRuleCache _categoryRuleCache;
		private readonly IDisposable _output;
		private readonly Subject<IList<LogEntry>> _logOutput = new Subject<IList<LogEntry>>();
		private readonly object _batchGate = new object();
		private readonly Stopwatch _batchClock;
		private readonly Timer _batchTimer;
		private readonly TaskCompletionSource<bool> _shutdown = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		private List<LogEntry> _pendingLogs;
		private long _outstandingEntries;
		private int _writerThreadId;
		private bool _disposed;

		public override void Dispose()
		{
			base.Dispose();
			lock (_batchGate)
			{
				if (!_disposed)
				{
					_disposed = true;
					_batchTimer.Dispose();
					PublishPendingBatch();

					if (Interlocked.Read(ref _outstandingEntries) == 0)
					{
						_shutdown.TrySetResult(true);
					}
					else
					{
						_logOutput.OnCompleted();
					}
				}
			}

			// A diagnostic listener can dispose the logger from the writer thread.
			if (Environment.CurrentManagedThreadId == Volatile.Read(ref _writerThreadId)) return;

			var timedOut = !_shutdown.Task.Wait(ShutdownTimeoutMilliseconds) && _shutdown.TrySetResult(false);
			var pendingEntries = timedOut ? Interlocked.Read(ref _outstandingEntries) : 0;
			_output.Dispose();
			if (timedOut)
			{
				FileLoggerEventSource.Log.ShutdownTimedOut(pendingEntries, ShutdownTimeoutMilliseconds);
			}
		}

		public override bool IsEnabled(LogLevel logLevel)
		{
			var defaultLevel = _settings.LogLevel.Default;
			return logLevel != LogLevel.None && defaultLevel != LogLevel.None && logLevel >= defaultLevel;
		}

		internal override bool IsEnabled(LogLevel logLevel, string category)
		{
			if (IsEnabled(logLevel)) return true;
			if (logLevel == LogLevel.None || _filterOptions == null) return false;

			// The factory already applies the winning rule. A matching File rule takes precedence over the fallback.
			var options = _filterOptions.CurrentValue;
			var cache = Volatile.Read(ref _categoryRuleCache);
			if (cache?.Options != options)
			{
				var updated = new CategoryRuleCache(options);
				var competing = Interlocked.CompareExchange(ref _categoryRuleCache, updated, cache);
				cache = competing?.Options == options ? competing : updated;
			}

			return cache.Matches(category);
		}

		public override void WriteLog(LogEntry log)
		{
			lock (_batchGate)
			{
				if (_disposed) return;
				if (_pendingLogs == null)
				{
					_pendingLogs = new List<LogEntry>();
					// Keep the original 500 ms boundaries even when the timer was idle.
					var delay = BatchIntervalMilliseconds - (int)(_batchClock.ElapsedMilliseconds % BatchIntervalMilliseconds);
					_batchTimer.Change(delay, Timeout.Infinite);
				}

				_pendingLogs.Add(log);
			}
		}

		private void DispatchBatch(object state)
		{
			lock (_batchGate)
			{
				PublishPendingBatch();
			}
		}

		// The caller holds _batchGate so the worker receives batches in acceptance order.
		private void PublishPendingBatch()
		{
			if (_pendingLogs == null) return;
			var logs = _pendingLogs;
			_pendingLogs = null;
			Interlocked.Add(ref _outstandingEntries, logs.Count);
			_logOutput.OnNext(logs);
		}

		private void WriteCore(IList<LogEntry> logs)
		{
			if (_shutdown.Task.IsCompleted) return;

			Volatile.Write(ref _writerThreadId, Environment.CurrentManagedThreadId);
			var settings = _settings;
			string currentFile = null;
			var operation = "ResolvePath";
			try
			{
				var folder = settings.OutputFolder;
				var template = settings.FileName;
				currentFile = GetFilePath(folder, template, 0);

				operation = "CreateDirectory";
				var directory = Path.GetDirectoryName(currentFile);
				if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
				{
					Directory.CreateDirectory(directory);
				}

				RotateFile(currentFile, folder, template, settings);
				operation = "Write";
				using var writer = new StreamWriter(currentFile, true, Encoding.UTF8);
				const string timestampFormat = "yyyy/MM/dd HH:mm:ss.fff";
				const string separator = " : ";
				const int timestampOffset = 4;
				Span<char> prefix = stackalloc char[64];
				"[ ] ".AsSpan().CopyTo(prefix);
				var timestampBuffer = prefix.Slice(timestampOffset, prefix.Length - timestampOffset - separator.Length);
				foreach (var log in logs)
				{
					var time = settings.LocalTime ? log.Time.ToLocalTime() : log.Time;
					prefix[1] = GetLevelInitial(log.Level);
					if (time.TryFormat(timestampBuffer, out var timestampLength, timestampFormat))
					{
						var separatorOffset = timestampOffset + timestampLength;
						separator.AsSpan().CopyTo(prefix.Slice(separatorOffset));
						writer.Write(prefix.Slice(0, separatorOffset + separator.Length));
					}
					else
					{
						// A custom culture can use separators longer than the buffer.
						writer.Write(prefix.Slice(0, timestampOffset));
						writer.Write(time.ToString(timestampFormat));
						writer.Write(separator);
					}
					writer.WriteLine(log.Text);
				}
			}
			catch (Exception exception)
			{
				FileLoggerEventSource.Log.ReportFailure(operation, currentFile, logs.Count, exception);
			}
			finally
			{
				Volatile.Write(ref _writerThreadId, 0);
				Interlocked.Add(ref _outstandingEntries, -logs.Count);
			}
		}

		private static void RotateFile(string currentFile, string folder, string template, FileLoggerOptions settings)
		{
			try
			{
				var info = new FileInfo(currentFile);
				if (!info.Exists || info.Length <= settings.MaxFileSize) return;

				System.Diagnostics.Debug.WriteLine($"Switch file. {info.Length} > {settings.MaxFileSize} bytes");
				var index = settings.RetainFileCount - 1;
				var fileName = GetFilePath(folder, template, index);
				File.Delete(fileName);
				for (; index > 0; index--)
				{
					var original = GetFilePath(folder, template, index - 1);
					if (File.Exists(original)) File.Move(original, fileName);
					fileName = original;
				}
			}
			catch (Exception exception)
			{
				FileLoggerEventSource.Log.ReportFailure("Rotate", currentFile, 0, exception);
			}
		}

		private static char GetLevelInitial(LogLevel level) => level switch
		{
			LogLevel.Trace => 'T',
			LogLevel.Debug => 'D',
			LogLevel.Information => 'I',
			LogLevel.Warning => 'W',
			LogLevel.Error => 'E',
			LogLevel.Critical => 'C',
			LogLevel.None => 'N',
			_ => level.ToString()[0]
		};

		public FileLoggerProvider(IOptionsMonitor<FileLoggerOptions> settings)
			: this(settings, null)
		{
		}

		internal FileLoggerProvider(IOptionsMonitor<FileLoggerOptions> settings, IOptionsMonitor<LoggerFilterOptions> filterOptions)
			: this(settings.CurrentValue)
		{
			_filterOptions = filterOptions;
			SettingsChangeToken = settings.OnChange(ReloadSettings);
		}

		public FileLoggerProvider(FileLoggerOptions settings)
		{
			_settings = settings;
			GetFilePath(settings.OutputFolder, settings.FileName, 0);
			System.Diagnostics.Debug.WriteLine($"Initialize FileLoggerProvider. OutputFolder={settings.OutputFolder}, FileName={settings.FileName}, MaxFileSize={settings.MaxFileSize}, RetainFileCount={settings.RetainFileCount}");
			// Hand off completed batches so file I/O does not run under the batch lock.
			_output = _logOutput.ObserveOn(TaskPoolScheduler.Default)
				.Subscribe(WriteCore, () => _shutdown.TrySetResult(true));
			_batchClock = Stopwatch.StartNew();
			_batchTimer = new Timer(DispatchBatch, null, Timeout.Infinite, Timeout.Infinite);
		}

		private void ReloadSettings(FileLoggerOptions settings)
		{
			try
			{
				GetFilePath(settings.OutputFolder, settings.FileName, 0);
				_settings = settings;
			}
			catch (Exception exception) when (exception is ArgumentException || exception is FormatException)
			{
				System.Diagnostics.Debug.WriteLine($"Invalid FileLogger output path: {exception.Message}");
				FileLoggerEventSource.Log.ReportFailure("ReloadSettings", null, 0, exception);
			}
		}

		private static string GetFilePath(string folder, string template, int index) =>
			Path.Combine(folder, string.Format(template, index));

		private sealed class CategoryRuleCache
		{
			private readonly string[] _patterns;
			private readonly bool _matchesAll;
			private readonly ConcurrentDictionary<string, bool> _matches =
				new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

			public CategoryRuleCache(LoggerFilterOptions options)
			{
				Options = options;
				var patterns = new List<string>();
				foreach (var rule in options.Rules)
				{
					if (rule.ProviderName != Alias && rule.ProviderName != ProviderName) continue;
					if (rule.CategoryName == null)
					{
						_matchesAll = true;
						break;
					}
					patterns.Add(rule.CategoryName);
				}
				_patterns = patterns.ToArray();
			}

			public LoggerFilterOptions Options { get; }

			public bool Matches(string category)
			{
				if (_matchesAll) return true;
				if (_patterns.Length == 0) return false;
				return _matches.TryGetValue(category, out var matched)
					? matched
					: _matches.GetOrAdd(category, MatchesPattern(category));
			}

			private bool MatchesPattern(string category)
			{
				var name = category.AsSpan();
				foreach (var rule in _patterns)
				{
					var pattern = rule.AsSpan();
					var wildcard = pattern.IndexOf('*');
					if (wildcard < 0 ? name.StartsWith(pattern, StringComparison.OrdinalIgnoreCase)
						: name.StartsWith(pattern.Slice(0, wildcard), StringComparison.OrdinalIgnoreCase) &&
						  name.EndsWith(pattern.Slice(wildcard + 1), StringComparison.OrdinalIgnoreCase))
					{
						return true;
					}
				}

				return false;
			}
		}

	}
}
