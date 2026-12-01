using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.Extensions.Logging;

namespace FileLogger
{
	internal class Logger : ILogger
	{
		private readonly LoggerProvider _loggerProvider;
		private readonly string _category;

		public Logger(LoggerProvider provider, string category)
		{
			_loggerProvider = provider;
			_category = category;
		}

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
		{
			if (!IsEnabled(logLevel)) return;
			var entry = new LogEntry
			{
				Time = DateTime.UtcNow,
				Level = logLevel,
				EventId = eventId,
				Exception = exception
			};
			entry.Text = formatter != null ? formatter(state, exception) : state.ToString();
			if (exception != null)
			{
				entry.Text += "\n" + exception.GetType() + ": " + MakeExceptionStrings(exception) + ReplaceStackTracePath(exception.StackTrace);
			}

			_loggerProvider.WriteLog(entry);
		}
		public bool IsEnabled(LogLevel logLevel)
		{
			return _loggerProvider.IsEnabled(logLevel, _category);
		}
		public IDisposable BeginScope<TState>(TState state)
		{
			return _loggerProvider.ScopeProvider.Push(state);
		}

		private static string MakeExceptionStrings(Exception exp)
		{
			var builder = new StringBuilder();
			var e = exp;
			while (e != null)
			{
				builder.AppendLine(e.Message);
				e = e.InnerException;
			}
			return builder.ToString();
		}
		private static string ReplaceStackTracePath(string trace)
		{
			if (string.IsNullOrEmpty(trace)) return "";
			var path = trace.Split('\n');
			var retVal = "";
			foreach (var s in path)
			{
				if (s.IndexOf('\\') >= 0)
				{
					retVal += s.Substring(0, s.LastIndexOf(')') + 2);
					retVal += s.Substring(s.LastIndexOf('\\'));
					retVal += "\n";
				}
				else
				{
					retVal += s + "\n";
				}
			}

			return retVal.TrimEnd('\n');
		}

	}
}
