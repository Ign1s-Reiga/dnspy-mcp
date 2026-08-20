using System;
using System.Collections.Generic;

namespace DnSpyMCP.Transport {
	enum LogLevel {
		Info,
		Warning,
		Error,
	}

	/// <summary>
	/// Deliberately tiny: a ring buffer plus an optional sink. <see cref="McpServerController"/>
	/// installs a sink that mirrors everything into dnSpy's Output window.
	/// </summary>
	static class Logger {
		const int MaxBufferedLines = 500;

		static readonly object lockObj = new object();
		static readonly Queue<string> buffer = new Queue<string>();

		/// <summary>Called for every line. Implementations must not throw and must be thread-safe.</summary>
		public static Action<LogLevel, string>? Sink;

		public static void Info(string message) => Write(LogLevel.Info, message);
		public static void Warning(string message) => Write(LogLevel.Warning, message);

		public static void Error(string message, Exception? exception = null) =>
			Write(LogLevel.Error, exception is null ? message : $"{message}: {exception}");

		static void Write(LogLevel level, string message) {
			var line = $"[{DateTime.Now:HH:mm:ss}] {level.ToString().ToUpperInvariant()}: {message}";
			lock (lockObj) {
				buffer.Enqueue(line);
				while (buffer.Count > MaxBufferedLines)
					buffer.Dequeue();
			}
			System.Diagnostics.Debug.WriteLine("[dnSpy-mcp] " + line);
			try {
				Sink?.Invoke(level, line);
			}
			catch (Exception) {
				// A broken sink must never take down a request.
			}
		}

		public static string[] GetRecentLines() {
			lock (lockObj)
				return buffer.ToArray();
		}
	}
}
