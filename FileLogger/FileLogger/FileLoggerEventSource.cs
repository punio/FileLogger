using System;
using System.Diagnostics.Tracing;

namespace FileLogger
{
	[EventSource(Name = "Punio-FileLogger")]
	internal sealed class FileLoggerEventSource : EventSource
	{
		internal static readonly FileLoggerEventSource Log = new FileLoggerEventSource();

		private FileLoggerEventSource()
		{
		}

		[NonEvent]
		internal void ReportFailure(string operation, string path, int affectedEntries, Exception exception)
		{
			if (IsEnabled(EventLevel.Error, EventKeywords.None))
			{
				FileOperationFailed(operation, path ?? "", affectedEntries, exception.GetType().FullName, exception.Message);
			}
		}

		[Event(1, Level = EventLevel.Error)]
		public void FileOperationFailed(string operation, string path, int affectedEntries, string errorType, string message)
		{
			WriteEvent(1, operation, path, affectedEntries, errorType, message);
		}

		[Event(2, Level = EventLevel.Warning)]
		public void ShutdownTimedOut(long pendingEntries, long timeoutMilliseconds)
		{
			if (IsEnabled(EventLevel.Warning, EventKeywords.None))
			{
				WriteEvent(2, pendingEntries, timeoutMilliseconds);
			}
		}
	}
}
